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

    /// <summary>Rows needed for a FULL stack. <see cref="StackViewModel.MaxItems"/> is the cap on
    /// what a stack ever enumerates, so this is the maximum — the manifest declares the intrinsic
    /// size built from it, and <see cref="RowsFor"/> narrows it to the content.</summary>
    internal const int Rows = (StackViewModel.MaxItems + Columns - 1) / Columns;

    /// <summary>
    /// Rows actually needed for <paramref name="count"/> items — 1 at minimum, because an EMPTY
    /// folder still paints "No recent items" and a zero-height surface is not a thing the bar can
    /// build (stacks-switchover Task 6b, bevel-kn5g).
    ///
    /// <para>This is the half of auto-sizing the painter can own. The other half could not exist
    /// until Task 6b: the BAR sizes both the bitmap and the Image's logical footprint, and
    /// <c>SurfaceFrameReader</c> refuses a frame of any other size by design — so painting fewer
    /// rows without telling the bar would have every frame refused, silently. The component reports
    /// <see cref="IntrinsicHeightFor"/> through an <c>IntrinsicSizeRequest</c> and paints this many
    /// rows once the matching assignment comes back.</para>
    /// </summary>
    internal static int RowsFor(int count)
        => Math.Clamp((count + Columns - 1) / Columns, 1, Rows);

    /// <summary>
    /// The surface's declared intrinsic (LOGICAL) size — derived from the cell geometry above rather
    /// than written out, so a cell-size change cannot leave the manifest declaring a box the grid no
    /// longer fits in.
    ///
    /// <para><b>The MANIFEST's declared size, i.e. the maximum</b> — not what every frame is painted
    /// at. bevel-kn5g was filed because it WAS: the legacy flyout auto-sized to its content, so a
    /// two-file stack was a two-cell flyout, while this painted the full four-row region however few
    /// files there were, for every folder under roughly 13 items. There was no honest in-contract fix
    /// at the time (the bar sizes both the bitmap and the Image's logical footprint from this, and
    /// <c>SurfaceFrameReader</c> refuses any other size by design), so what was missing was a
    /// component→bar "my intrinsic size is now WxH" signal. Task 6b added it
    /// (<c>IntrinsicSizeRequest</c>), and <see cref="IntrinsicHeightFor"/> is what the component
    /// reports through it.</para>
    /// </summary>
    internal const int IntrinsicWidth = (int)(Pad * 2 + Columns * CellWidth);

    internal const int IntrinsicHeight = (int)(Pad * 2 + Rows * CellHeight);

    /// <summary>The intrinsic (LOGICAL) height for <paramref name="count"/> items — what the
    /// component reports to the bar, and what it then paints at. Equals
    /// <see cref="IntrinsicHeight"/> for a full stack.</summary>
    internal static int IntrinsicHeightFor(int count)
        => (int)(Pad * 2 + RowsFor(count) * CellHeight);

    // Last-resort colours for a component the bar has pushed NO tokens to (see the class doc). The
    // Win2000 defaults, so the grid is legible rather than invisible in that window.
    /// <summary>The pushed token for text inside a flyout; see <c>ComponentBarHost.CurrentTokens</c>.</summary>
    internal const string FlyoutTextToken = "Bevel.Brush.ButtonText";

    private static readonly Color FallbackText = Color.FromRgb(0x00, 0x00, 0x00);
    private static readonly Color FallbackShadow = Color.FromRgb(0x80, 0x80, 0x80);
    private static readonly Color FallbackHighlight = Color.FromRgb(0xFF, 0xFF, 0xFF);
    private static readonly Color FallbackSelection = Color.FromRgb(0x0A, 0x24, 0x6A);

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
    internal static (int Width, int Height) DeviceSize(double scale) => DeviceSizeFor(
        StackViewModel.MaxItems, scale);

    /// <summary>
    /// As <see cref="DeviceSize"/>, for the intrinsic size <paramref name="count"/> items need
    /// (stacks-switchover Task 6b) — the size the component actually paints, and the size its
    /// <c>IntrinsicSizeRequest</c> made the bar rebuild its bitmap at. The rounding rule is
    /// unchanged and still exactly <c>SurfaceHost.DeviceSize</c>'s; what changed is which intrinsic
    /// height goes into it.
    /// </summary>
    internal static (int Width, int Height) DeviceSizeFor(int count, double scale) => (
        Math.Max(1, (int)Math.Round(IntrinsicWidth * scale)),
        Math.Max(1, (int)Math.Round(IntrinsicHeightFor(count) * scale)));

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

        // Task 6b: the logical box is the one THIS many items produced, not the manifest's maximum —
        // the same value the component reported and the bar rebuilt its bitmap at. Using the maximum
        // here against a shrunken bitmap would scale every tap's row by up to 4x.
        var rows = RowsFor(count);
        var logicalX = point.X * (double)IntrinsicWidth / deviceWidth;
        var logicalY = point.Y * (double)IntrinsicHeightFor(count) / deviceHeight;

        var column = (int)Math.Floor((logicalX - Pad) / CellWidth);
        var row = (int)Math.Floor((logicalY - Pad) / CellHeight);
        if (column < 0 || column >= Columns || row < 0 || row >= rows) return -1;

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
        IReadOnlyDictionary<string, string>? argb, int hoveredIndex = -1)
    {
        // Loud rather than corrupting: every AvaloniaObject constructor below asserts this anyway,
        // but it does so with a message that says nothing about surfaces.
        Dispatcher.UIThread.VerifyAccess();

        // Task 6b: as tall as the content needs. The bar was told this height through an
        // IntrinsicSizeRequest and rebuilt its bitmap at it; a frame painted before that round trip
        // completes is simply not published (StackComponent.PublishFrame gates on the assignment's
        // device size), so the two can never blit at mismatched sizes.
        var logicalHeight = IntrinsicHeightFor(cells.Count);
        var (deviceWidth, deviceHeight) = DeviceSizeFor(cells.Count, scale);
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

        var root = BuildTree(cells, focusedIndex, hoveredIndex, argb);
        root.Measure(new Size(IntrinsicWidth, logicalHeight));
        root.Arrange(new Rect(0, 0, IntrinsicWidth, logicalHeight));

        // The dpi vector is derived from the ACTUAL device size rather than from `scale`, so the
        // arranged logical tree fills the bitmap exactly even where Math.Round moved the device size
        // off intrinsic*scale (98 * 1.25 = 122.5 → 122, i.e. an effective 1.2449).
        var dpi = new Vector(
            96.0 * deviceWidth / IntrinsicWidth, 96.0 * deviceHeight / logicalHeight);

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
        IReadOnlyList<StackCell> cells, int focusedIndex, int hoveredIndex,
        IReadOnlyDictionary<string, string>? argb)
    {
        // The grid lives in a flyout, so it takes the popup's ink, not the bar's (white on some themes).
        var text = Brush(argb, FlyoutTextToken, FallbackText);
        var shadow = Brush(argb, "Bevel.Brush.ButtonShadow", FallbackShadow);
        var highlight = Brush(argb, "Bevel.Brush.ButtonHighlight", FallbackHighlight);
        var selection = Brush(argb, Bevel.UI.ThemeTokens.BrushHighlight, FallbackSelection);
        var selectionText = Brush(argb, Bevel.UI.ThemeTokens.BrushHighlightText, FallbackHighlight);
        var face = Face(argb);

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
                FontFamily = face,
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
                Height = RowsFor(cells.Count) * CellHeight,
            };
            for (var i = 0; i < cells.Count && i < Columns * Rows; i++)
            {
                var hovered = i == hoveredIndex;
                grid.Children.Add(BuildCell(
                    cells[i], i == focusedIndex, hovered ? selection : null,
                    hovered ? selectionText : text, shadow, highlight, face));
            }
            content = grid;
        }

        // No background: the surface composites over whatever the bar's own themed flyout chrome
        // painted behind it, so the grid must not re-paint a face colour of its own on top of it.
        var root = new Border
        {
            Width = IntrinsicWidth,
            Height = IntrinsicHeightFor(cells.Count),
            Padding = new Thickness(Pad),
            Child = content,
        };

        // ANTIALIAS the text explicitly. CLAUDE.md forbids disabling antialiasing, and this tree
        // disables it by default without saying so: the unspecified mode resolves against the render
        // target, and a RenderTargetBitmap with a transparent backdrop rasterizes glyphs ALIASED —
        // measured against the legacy flyout's identical FontSize="10" labels, which came out
        // subpixel-antialiased in a real window while these came out hard black blocks.
        // Antialias (grayscale), not SubpixelAntialias: LCD filtering needs a known opaque
        // background to tint against, and this surface is published with alpha for the bar's own
        // chrome to show through.
        //
        // ── EVERY rendering-quality default in this painter, swept (Task 7 fix round 1) ──
        // A detached tree inherits NOTHING, so each of these resolves from the render target rather
        // than from the shell, and two of the five were resolving wrong. The five are the whole of
        // Avalonia's RenderOptions surface; this list is the record so the next reader does not have
        // to re-derive it.
        //
        //   TextRenderingMode       WRONG by default here (Alias). Set, right here. Measured.
        //   BitmapInterpolationMode WRONG by default here (cheap). Set per preview Image in
        //                           BuildCell — same defect, same cause, nine lines apart, and the
        //                           reason this list exists at all.
        //   EdgeMode                correct by default. MEASURED, not assumed — a focused two-cell
        //                           grid carries 371 partial-alpha pixels as it stands and 144 with
        //                           EdgeMode.Aliased forced, so Unspecified really does resolve to
        //                           antialiased geometry here even though Unspecified text did not.
        //                           Deliberately left unset rather than pinned: the same call
        //                           PrimitiveRenderer.BuildSurfaceFocusAdorner documents NOT making,
        //                           for the same CLAUDE.md rule.
        //   BitmapBlendingMode      correct by default (SourceOver). The grid composites over the
        //                           bar's flyout chrome, which is exactly SourceOver's job.
        //   RequiresFullOpacityHandling  not applicable: nothing here uses a non-trivial opacity
        //                           group, and forcing it would cost an offscreen buffer per paint.
        RenderOptions.SetTextRenderingMode(root, TextRenderingMode.Antialias);
        return root;
    }

    private static Control BuildCell(
        StackCell cell, bool focused, IBrush? background, IBrush text, IBrush shadow, IBrush highlight,
        FontFamily face)
    {
        // Only a REAL content preview gets the sunken photo frame — the same rule the legacy flyout's
        // `Border.preview.content` style encodes, so a generic type icon never passes itself off as a
        // picture of the file. A cell whose thumbnail has NOT ARRIVED YET gets the frame with no fill:
        // the tile outline plus the filename below reads as "loading", where a bare empty cell would
        // read as a broken one.
        var pending = cell.Preview is null;

        // HIGH-QUALITY downscaling, explicitly (Task 7 fix round 1). A thumbnail arrives far larger
        // than the 68x64 frame it is drawn into, and the unspecified interpolation mode resolves to
        // the cheap one — the legacy flyout's own Image carried
        // RenderOptions.BitmapInterpolationMode="HighQuality" for exactly this reason, and dropping
        // it in the migration was a silent quality regression. This is the SAME class of defect as
        // the aliased text above: a rendering-quality default that is wrong for this tree and says
        // nothing about itself. See Face()/the TextRenderingMode note for the swept list.
        var preview = new Image
        {
            Source = cell.Preview,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapInterpolationMode(preview, BitmapInterpolationMode.HighQuality);

        var frame = new Border
        {
            Width = 68,
            Height = 64,
            Padding = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            BorderThickness = new Thickness(cell.IsContentPreview || pending ? 1 : 0),
            BorderBrush = shadow,
            Background = cell.IsContentPreview ? highlight : null,
            Child = preview,
        };

        var label = new TextBlock
        {
            Text = cell.Name,
            FontFamily = face,
            FontSize = 10,
            Foreground = text,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var body = new StackPanel { Spacing = 3, Children = { frame, label } };
        var cellRoot = new Panel { Margin = new Thickness(1) };
        cellRoot.Children.Add(new Border { Padding = new Thickness(3), Background = background, Child = body });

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

    /// <summary>
    /// The shell's UI face, from the pushed <c>Bevel.Font.UI</c> token.
    ///
    /// <para>It has to be pushed and set EXPLICITLY, because this tree is detached: font family
    /// inherits down a visual tree from the application's <c>ContentControlThemeFontFamily</c>, and
    /// a tree with no parent inherits nothing. Left unset, the labels render in Avalonia's default
    /// fallback face — measured against the legacy flyout's identical <c>FontSize="10"</c> labels,
    /// that came out heavier, differently spaced and with no antialiasing at all, which CLAUDE.md
    /// forbids outright. <see cref="FontFamily.Default"/> is the honest fallback for "the bar pushed
    /// no font", the same role <see cref="FallbackText"/> plays for colour.</para>
    /// </summary>
    private static FontFamily Face(IReadOnlyDictionary<string, string>? argb)
    {
        if (argb is null || !argb.TryGetValue(Bevel.UI.ThemeTokens.FontUI, out var raw)
            || string.IsNullOrWhiteSpace(raw))
            return FontFamily.Default;
        try { return FontFamily.Parse(raw); }
        catch { return FontFamily.Default; }   // a token is bar input; never throw at the bar (spec §6)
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
