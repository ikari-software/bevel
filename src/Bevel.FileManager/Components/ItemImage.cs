using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Bevel.Core.Vfs;
using Bevel.Pal.Abstractions;
using Bevel.UI;

namespace Bevel.FileManager.Components;

/// <summary>
/// One row's icon: the theme's vector glyph immediately, replaced by a real bitmap when one is
/// available (bevel-ioxx). Two sources, both loaded off the UI thread:
/// <list type="bullet">
/// <item><see cref="IconKey.NativeRef"/> — the file's own platform icon (a macOS <c>.app</c> bundle's
/// identity), through <see cref="IconLoader"/>.</item>
/// <item><see cref="WantPreview"/> — a content preview in Thumbnails view, through
/// <see cref="PreviewLoader"/>, and only when the provider says it can decode this file. A preview
/// that fails leaves the glyph in place rather than downgrading to a different, smaller icon.</item>
/// </list>
///
/// The load starts in <see cref="OnAttachedToVisualTree(VisualTreeAttachmentEventArgs)"/>, so only
/// REALIZED rows ever request an image — a 100k folder costs one request per visible cell, not one
/// per file. The finished bitmap is only applied while this row is still attached to the same key
/// (a recycled container that moved on ignores the stale result). Glyphs rebuild themselves on a
/// live theme switch (<see cref="GlyphIcon"/>), so a themed row never keeps a stale palette.
/// </summary>
public sealed class ItemImage : Decorator
{
    private readonly IconLoader? _icons;
    private readonly PreviewLoader? _previews;
    private IconKey _key;
    private int _size = 16;
    private bool _wantPreview;
    private Bitmap? _bitmap;
    private int _token;
    private bool _attached;

    public ItemImage() { }

    /// <param name="icons">The shared icon pipeline; null renders glyphs only.</param>
    /// <param name="previews">The listing's preview pipeline (Thumbnails view); null disables previews.</param>
    public ItemImage(IconLoader? icons, PreviewLoader? previews)
    {
        _icons = icons;
        _previews = previews;
    }

    /// <summary>The semantic key plus, for a bundle, the native path its own icon comes from.</summary>
    public IconKey Key
    {
        get => _key;
        set { if (_key == value) return; _key = value; Rebuild(); }
    }

    /// <summary>Rendered size in DIPs — the glyph and the bitmap both fill this square.</summary>
    public int Size
    {
        get => _size;
        set { if (_size == value) return; _size = value; Rebuild(); }
    }

    /// <summary>The native file path used for a content preview; null for non-local rows.</summary>
    public string? LocalPath { get; set; }

    /// <summary>The file's last-write ticks, so a file replaced under the same name re-decodes.</summary>
    public long Stamp { get; set; }

    /// <summary>Thumbnails view: ask for a content preview when the provider can decode the file.</summary>
    public bool WantPreview
    {
        get => _wantPreview;
        set { if (_wantPreview == value) return; _wantPreview = value; }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Rebuild();
        _ = LoadAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _token++;   // a completing load is now stale
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>The glyph now, or the loaded bitmap once it has arrived.</summary>
    private void Rebuild()
    {
        if (_bitmap is not null)
        {
            Child = new Image
            {
                Source = _bitmap,
                Width = _size,
                Height = _size,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            return;
        }
        Child = GlyphIcon.For(_key, _size);
    }

    private async Task LoadAsync()
    {
        if (!_attached) return;
        var token = ++_token;
        var key = _key;
        var size = _size;
        var path = LocalPath;
        var stamp = Stamp;
        Bitmap? bitmap = null;

        try
        {
            if (_wantPreview && _previews is not null && _previews.CanPreview(path))
            {
                var cell = await _previews.LoadAsync(path, stamp).ConfigureAwait(false);
                if (cell.IsContentPreview) bitmap = cell.Image;
            }
            else if (key.NativeRef is { Length: > 0 } native && _icons is not null)
            {
                bitmap = await _icons.LoadAsync(native, size).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // An icon or preview is a nicety: the vector glyph is already on screen.
            System.Diagnostics.Trace.TraceWarning($"[Bevel.FileManager] ItemImage swallowed: {ex.GetType().Name}: {ex.Message}");
        }

        if (bitmap is null) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!_attached || token != _token) return;   // detached or re-keyed meanwhile
            _bitmap = bitmap;
            Rebuild();
        });
    }
}
