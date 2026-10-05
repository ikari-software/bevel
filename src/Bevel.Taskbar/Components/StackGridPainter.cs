using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Bevel.Pal.Abstractions;

namespace Bevel.Taskbar.Components;

/// <summary>One cell of a stack's preview grid, flattened out of <see cref="StackFileViewModel"/> so the
/// painter can be driven (and tested) without a live folder behind it. <paramref name="Preview"/> is null
/// while the off-thread thumbnail load is still in flight — see <see cref="StackGridPainter"/>'s own doc
/// on what gets painted in that window.</summary>
internal readonly record struct StackCell(string Name, Bitmap? Preview, bool IsContentPreview);

/// <summary>
/// Paints a folder stack's preview grid into BGRA device pixels, for publication through that surface's
/// <c>SurfaceFrameBuffer</c>. This is the pixel half of making the Downloads stack a real component: the
/// bar renders every OTHER primitive the stack declares with the bar's own themed controls, and only the
/// grid — a region with internal structure the vocabulary cannot express — travels as pixels.
///
/// <para><b>Why this hand-builds the tree instead of rendering <c>StackFlyoutView</c>.</b> The plan's
/// brief asked for the existing XAML grid to be reused via <c>RenderTargetBitmap</c>. MEASURED: it
/// cannot be, because a surface painter has no window to put it in. Rendering
/// <c>StackFlyoutView</c> (a <see cref="UserControl"/>, i.e. a TEMPLATED control, containing a
/// templated <see cref="ItemsControl"/>) produced <b>0</b> non-transparent pixels detached and
/// <b>0</b> inside an unshown <see cref="Window"/> whose layout was driven with
/// <c>UpdateLayout()</c> (the view's <c>Bounds</c> stayed <c>0,0,0,0</c> — an unshown window runs no
/// layout pass at all), against <b>19,590</b> once that same window was actually <c>Show()</c>n.
/// Styling and template application need an attachment to a live logical tree; a resource lookup for
/// <c>Bevel.Brush.ButtonShadow</c> on the detached view returned false as well. A background painter
/// cannot <c>Show()</c> a window — Bevel's own taskbar would enumerate it — so the tree it renders has
/// to consist only of visuals that need no template and no style: <see cref="Border"/>,
/// <see cref="StackPanel"/>/<see cref="WrapPanel"/>, <see cref="TextBlock"/>, <see cref="Image"/>,
/// <see cref="Rectangle"/>. MEASURED for exactly this shape: <b>18,553</b> non-transparent pixels at
/// scale 1.0 and <b>73,493</b> at 2.0 (≈4x — the dpi vector scales the content, which is what makes
/// the HiDPI path real). This is the same idiom <c>ToolbarIcons.Raster</c> and
/// <c>Bevel.IconPreview</c> already use in this repo, and the reason both of them also hold explicit
/// brushes rather than <c>DynamicResource</c> bindings.
///
/// <para>The cell geometry below is therefore the ONE definition the grid has, which is also what
/// spec §3.3 requires: the bar must never learn a surface's internal structure, so cell size lives
/// here — next to <see cref="CellIndexAt"/>, the inverse mapping that turns a published tap position
/// back into a cell — and nowhere else.</para></para>
///
/// <para><b>Colours come from the PUSHED theme tokens, never <c>DynamicResource</c></b> (spec §3.3
/// rule 2, and <c>IComponentChannel.PushThemeAsync</c>'s own doc: a surface "gets no automatic
/// recolouring the way an ordinary Bevel control bound to a DynamicResource does"). A detached tree
/// could not resolve a dynamic resource anyway — measured above — so the contract's rule and the
/// mechanics agree here. <see cref="FallbackFace"/> and friends are NOT theme colours: they are the
/// last resort for "the bar pushed no tokens at all", which <c>ComponentBarHost.ApplyCoreAsync</c>'s
/// guaranteed connect-time push makes reachable only before the bar's first
/// <c>OnThemeChanged</c>.</para>
///
/// <para><b>UI THREAD ONLY.</b> Avalonia asserts thread access in <c>AvaloniaObject</c>'s constructor
/// ("Call from invalid thread" — measured), so every control this builds has to be built on the UI
/// thread. Only the control building and the rasterization are here; writing the result into shared
/// memory and announcing it is the caller's job, off-thread (see <see cref="StackComponent"/>).</para>
/// </summary>
internal static class StackGridPainter
{
    /// <summary>Cells per row — 4, the width the legacy flyout's <c>MaxWidth="320"</c> produced
    /// against its 78-DIP item width, so the migrated grid lays out identically.</summary>
    internal const int Columns = 4;

    internal const double CellWidth = 78;
    internal const double CellHeight = 98;

    /// <summary>Inset around the grid, matching the legacy flyout's <c>Margin="2"</c>.</summary>
    internal const double Pad = 2;

    /// <summary>Rows needed for a full stack. <see cref="StackViewModel.MaxItems"/> is the cap on what
    /// a stack ever enumerates, so this is a constant rather than a function of the current item
    /// count: a surface declares ONE intrinsic size (spec §3.3 rule 3) and must not resize itself as
    /// files come and go.</summary>
    internal const int Rows = (StackViewModel.MaxItems + Columns - 1) / Columns;

    /// <summary>
    /// The surface's declared intrinsic (LOGICAL) size — derived from the cell geometry above rather
    /// than written out, so a cell-size change cannot leave the manifest declaring a box the grid no
    /// longer fits in.
    ///
    /// <para><b>FIXED, and that is a known regression (bevel-kn5g, a Task 7 blocker).</b> The legacy
    /// flyout auto-sized to its content, so a two-file stack was a two-cell flyout; this paints the
    /// full four-row region however few files there are. Assessed and found to have no honest
    /// in-contract fix rather than accepted: the BAR sizes both the bitmap and the Image's logical
    /// footprint from this constant, <c>SurfaceFrameReader</c> refuses any frame of a different size
    /// by design, and the alternatives (centre the short grid; declare one row and page) either move
    /// the empty space or hide 12 of 16 files behind navigation the bar cannot drive. What is missing
    /// is a component→bar "my intrinsic size is now WxH" signal — the same absent metadata channel as
    /// the missing slot assignment (bevel-gfsi) — which is contract surface, not a painter change.
    /// See the bead for the full reasoning.</para>
    /// </summary>
    internal const int IntrinsicWidth = (int)(Pad * 2 + Columns * CellWidth);

    internal const int IntrinsicHeight = (int)(Pad * 2 + Rows * CellHeight);

    // Last-resort colours for a component the bar has pushed NO tokens to (see the class doc). The
    // Win2000 defaults, so the grid is legible rather than invisible in that window.
    private static readonly Color FallbackText = Color.FromRgb(0x00, 0x00, 0x00);
    private static readonly Color FallbackShadow = Color.FromRgb(0x80, 0x80, 0x80);
    private static readonly Color FallbackHighlight = Color.FromRgb(0xFF, 0xFF, 0xFF);

    /// <summary>
    /// Per-frame ceiling, expressed in PIXELS. 16 Mpx (64 MiB of BGRA) is far past any real display —
    /// a 4x grid is ~0.5 Mpx — and exists only so an absurd pushed scale fails LOUDLY here instead of
    /// silently: <see cref="DeviceSize"/> deliberately clamps nothing, because the moment it
    /// normalizes a scale differently from <c>SurfaceHost.DeviceSize</c> the two disagree and every
    /// frame is refused with nothing logged (fix round 1). So the scale is honoured verbatim, and the
    /// ONE place an impossible one is rejected is <see cref="Render"/>, which says so.
    ///
    /// <para><b>PIXELS, not bytes, and that is the whole point (fix round 2).</b> The limit was a byte
    /// count, and the guard that enforced it computed <c>(long)width * height * 4</c> — which is the
    /// FOURTH instance of this exact overflow in this codebase (after <c>MmfBgraPool.TryGet</c>,
    /// <c>PalImageBitmap</c>, and <c>SurfaceFrameBuffer</c>'s reader, one of which was fixed while an
    /// identical sibling survived 110 lines away in the same file). <c>(long)int.MaxValue *
    /// int.MaxValue</c> is ~4.6e18 and fits; the <c>* 4</c> wraps it NEGATIVE, so the loud-refusal
    /// branch was skipped for exactly the saturated/infinite-scale case its own doc claimed to handle.
    /// Dividing instead of multiplying fixes an instance; measuring in pixels removes the multiply
    /// from the comparison altogether, so there is no arithmetic left to get wrong.
    /// <c>(long)width * height</c> cannot overflow for <c>int</c> operands, which is the invariant
    /// every one of these guards actually needs.</para>
    /// </summary>
    internal const long MaxFramePixels = 16L * 1024 * 1024;

    /// <summary>The same ceiling in bytes, for a caller sizing a buffer rather than validating one.
    /// Derived from <see cref="MaxFramePixels"/> so the two can never drift; never used in a
    /// comparison against a computed <c>w * h * 4</c> — see that constant's own doc.</summary>
    internal const long MaxFrameBytes = MaxFramePixels * BytesPerPixel;

    /// <summary>BGRA, so 4 — named rather than spelled, since a literal <c>4</c> in a size computation
    /// is the shape all four of this codebase's overflow defects shared.</summary>
    internal const int BytesPerPixel = 4;

    /// <summary>
    /// The device pixel size this surface paints at for <paramref name="scale"/>. Replicates
    /// <c>SurfaceHost.DeviceSize</c> EXACTLY, banker's rounding included — the cross-process contract
    /// stated on <c>ThemePush.scale</c> in the proto: a component whose buffer disagrees with the
    /// bar's bitmap by a single device pixel has every frame refused, silently, forever.
    ///
    /// <para>"Exactly" means the identical expression, with no clamping, normalization or
    /// special-casing of its own — not even for a zero, negative, NaN or infinite scale. Those are
    /// absurd inputs, but the bar computes its bitmap size from the SAME expression, so whatever it
    /// does with them the two sides still agree, which is the only property that matters here. An
    /// earlier version of this component clamped the scale to [0.5, 8.0] before measuring; the bar
    /// does not, so outside that range the bar's bitmap and this buffer disagreed and every frame
    /// was refused silently — the exact failure mode this doc warns about, introduced by the guard
    /// meant to prevent a different one (fix round 1). The overflow that guard was really for is
    /// handled by <see cref="MaxFrameBytes"/> instead, where it can be loud.</para>
    /// </summary>
    internal static (int Width, int Height) DeviceSize(double scale) => (
        Math.Max(1, (int)Math.Round(IntrinsicWidth * scale)),
        Math.Max(1, (int)Math.Round(IntrinsicHeight * scale)));

    /// <summary>
    /// The cell a tap landed on, or -1 for the gaps between cells, outside the grid, or past the last
    /// item. <paramref name="point"/> is in the component's own PAINTED device-pixel space (the space
    /// <c>ComponentInput.Position</c> is documented to carry), so this divides by the bitmap's real
    /// device size and multiplies by the logical geometry above — the exact inverse of
    /// <c>PrimitiveRenderer.MapToPaintedSpace</c>, and ratio-based for the same reason: a bare
    /// <c>/ scale</c> disagrees with <c>Math.Round(intrinsic*scale)</c> whenever the product is not an
    /// integer, which is every 125% and 175% display.
    /// </summary>
    internal static int CellIndexAt(SurfacePoint point, int deviceWidth, int deviceHeight, int count)
    {
        if (count <= 0 || deviceWidth <= 0 || deviceHeight <= 0) return -1;

        var logicalX = point.X * (double)IntrinsicWidth / deviceWidth;
        var logicalY = point.Y * (double)IntrinsicHeight / deviceHeight;

        var column = (int)Math.Floor((logicalX - Pad) / CellWidth);
        var row = (int)Math.Floor((logicalY - Pad) / CellHeight);
        if (column < 0 || column >= Columns || row < 0 || row >= Rows) return -1;

        var index = row * Columns + column;
        return index < count ? index : -1;
    }

    /// <summary>
    /// Rasterizes <paramref name="cells"/> at <paramref name="scale"/>, in the palette
    /// <paramref name="argb"/> (the bar's last <c>PushThemeAsync</c>). Returns BGRA PREMULTIPLIED
    /// pixels with stride <c>width * 4</c> — the layout <c>PalImage</c> and
    /// <c>SurfaceFrameBuffer</c> both document and the format <c>SurfaceHost</c> pins its target
    /// <see cref="WriteableBitmap"/> to — or null when rasterization is unavailable (a headless
    /// platform with no drawing backend).
    ///
    /// <para>The transcode goes through a <see cref="WriteableBitmap"/> framebuffer rather than
    /// <c>Bitmap.CopyPixels(PixelRect, IntPtr, …)</c> deliberately: that raw overload copies in the
    /// SURFACE's own byte order, which is platform-dependent — MEASURED as B,G,R,A on Windows here
    /// while <c>Bevel.UI.Tests.EdgeRenderingTests</c> records R,G,B,A for the same call on macOS. The
    /// <see cref="ILockedFramebuffer"/> overload transcodes into the destination's declared format,
    /// so pinning that destination to <c>Bgra8888</c> + <c>AlphaFormat.Premul</c> makes the result
    /// correct on both.</para>
    /// </summary>
    internal static PalImage? Render(
        IReadOnlyList<StackCell> cells, int focusedIndex, double scale,
        IReadOnlyDictionary<string, string>? argb)
    {
        // Loud rather than corrupting: every AvaloniaObject constructor below asserts this anyway,
        // but it does so with a message that says nothing about surfaces.
        Dispatcher.UIThread.VerifyAccess();

        var (deviceWidth, deviceHeight) = DeviceSize(scale);
        // Compared in PIXELS: (long)w * h cannot overflow for int operands, where the byte form
        // (`* 4`) wraps negative at int.MaxValue square and skipped this branch entirely — see
        // MaxFramePixels' own doc, and the three sibling instances it names.
        var framePixels = (long)deviceWidth * deviceHeight;
        if (framePixels > MaxFramePixels)
        {
            // Loud, and the only place a scale is judged: see DeviceSize's own doc on why it refuses
            // to normalize one. Not an exception — a component must not throw at the bar over bar
            // input (spec §6) — but not silent either, which is what the removed clamp was.
            TaskbarLog.Info(
                $"stack surface refusing a {deviceWidth}x{deviceHeight} frame at scale {scale}: "
                + $"{framePixels} pixels is past the {MaxFramePixels} ceiling");
            return null;
        }

        var root = BuildTree(cells, focusedIndex, argb);
        root.Measure(new Size(IntrinsicWidth, IntrinsicHeight));
        root.Arrange(new Rect(0, 0, IntrinsicWidth, IntrinsicHeight));

        // The dpi vector is derived from the ACTUAL device size rather than from `scale`, so the
        // arranged logical tree fills the bitmap exactly even where Math.Round moved the device size
        // off intrinsic*scale (98 * 1.25 = 122.5 → 122, i.e. an effective 1.2449).
        var dpi = new Vector(
            96.0 * deviceWidth / IntrinsicWidth, 96.0 * deviceHeight / IntrinsicHeight);

        using var target = new RenderTargetBitmap(new PixelSize(deviceWidth, deviceHeight), dpi);
        target.Render(root);

        using var transcode = new WriteableBitmap(
            new PixelSize(deviceWidth, deviceHeight), dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        // From the ALREADY-VALIDATED pixel count, not a fresh `deviceWidth * deviceHeight * 4`:
        // that expression is int arithmetic and would wrap long before the ceiling above is reached.
        // It is correct here only because the guard ran first, and "correct because of a check twenty
        // lines up" is precisely how the sibling instances survived (fix round 2's inward sweep).
        var bgra = new byte[framePixels * BytesPerPixel];
        using (var framebuffer = transcode.Lock())
        {
            target.CopyPixels(framebuffer, AlphaFormat.Premul);
            var stride = deviceWidth * BytesPerPixel;
            for (var y = 0; y < deviceHeight; y++)
                Marshal.Copy(framebuffer.Address + y * framebuffer.RowBytes, bgra, y * stride, stride);
        }

        return new PalImage(deviceWidth, deviceHeight, bgra);
    }

    private static Control BuildTree(
        IReadOnlyList<StackCell> cells, int focusedIndex, IReadOnlyDictionary<string, string>? argb)
    {
        var text = Brush(argb, "Bevel.Brush.TrayText", FallbackText);
        var shadow = Brush(argb, "Bevel.Brush.ButtonShadow", FallbackShadow);
        var highlight = Brush(argb, "Bevel.Brush.ButtonHighlight", FallbackHighlight);

        Control content;
        if (cells.Count == 0)
        {
            // Review Focus 5: a folder that was deleted, or whose permissions were revoked, enumerates
            // empty — and an empty surface would be an invisible hole that reads as "the component
            // broke". Say so instead. The same message covers a genuinely empty folder, which is the
            // truth in both cases from the bar's side: there is nothing recent to show.
            content = new TextBlock
            {
                Text = "No recent items",
                FontSize = 11,
                Foreground = text,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            var grid = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                ItemWidth = CellWidth,
                ItemHeight = CellHeight,
                Width = Columns * CellWidth,
                Height = Rows * CellHeight,
            };
            for (var i = 0; i < cells.Count && i < Columns * Rows; i++)
                grid.Children.Add(BuildCell(cells[i], i == focusedIndex, text, shadow, highlight));
            content = grid;
        }

        // No background: the surface composites over whatever the bar's own themed flyout chrome
        // painted behind it, so the grid must not re-paint a face colour of its own on top of it.
        return new Border
        {
            Width = IntrinsicWidth,
            Height = IntrinsicHeight,
            Padding = new Thickness(Pad),
            Child = content,
        };
    }

    private static Control BuildCell(
        StackCell cell, bool focused, IBrush text, IBrush shadow, IBrush highlight)
    {
        // Only a REAL content preview gets the sunken photo frame — the same rule the legacy flyout's
        // `Border.preview.content` style encodes, so a generic type icon never passes itself off as a
        // picture of the file. A cell whose thumbnail has NOT ARRIVED YET gets the frame with no fill:
        // the tile outline plus the filename below reads as "loading", where a bare empty cell would
        // read as a broken one.
        var pending = cell.Preview is null;
        var frame = new Border
        {
            Width = 68,
            Height = 64,
            Padding = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            BorderThickness = new Thickness(cell.IsContentPreview || pending ? 1 : 0),
            BorderBrush = shadow,
            Background = cell.IsContentPreview ? highlight : null,
            Child = new Image
            {
                Source = cell.Preview,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var label = new TextBlock
        {
            Text = cell.Name,
            FontSize = 10,
            Foreground = text,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var body = new StackPanel { Spacing = 3, Children = { frame, label } };
        var cellRoot = new Panel { Margin = new Thickness(1) };
        cellRoot.Children.Add(new Border { Padding = new Thickness(3), Child = body });

        if (focused)
        {
            // The COMPONENT's own focus cursor, which only it can draw: the bar cannot, because it
            // does not know where cell N is (spec §3.3). A dotted rectangle in the pushed text colour
            // is the same visual language `PrimitiveRenderer.BuildSurfaceFocusAdorner` gives the
            // surface as a whole, and what stock Win32 chrome drew for a focused, unselected control.
            cellRoot.Children.Add(new Rectangle
            {
                Stroke = text,
                StrokeThickness = 1,
                StrokeDashArray = new AvaloniaList<double> { 1, 2 },
            });
        }

        return cellRoot;
    }

    /// <summary>One pushed token as a brush, falling back to <paramref name="fallback"/> when the bar
    /// pushed nothing for that key or pushed something unparseable. <c>ComponentBarHost.CurrentTokens</c>
    /// formats values with <c>Color.ToString()</c> ("#AARRGGBB"), which is exactly what
    /// <see cref="Color.TryParse(string, out Color)"/> reads back.</summary>
    private static IBrush Brush(IReadOnlyDictionary<string, string>? argb, string token, Color fallback)
        => new SolidColorBrush(
            argb is not null && argb.TryGetValue(token, out var raw) && Color.TryParse(raw, out var parsed)
                ? parsed
                : fallback);
}
