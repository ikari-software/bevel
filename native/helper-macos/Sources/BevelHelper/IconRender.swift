import AppKit

/// Renders `icon` into a `pixels`×`pixels` RGBA bitmap (logical size `points`×`points`) and returns it as
/// PNG bytes, or empty Data on any failure. Shared by the window and tray services' app-icon fallbacks.
func renderIconPNG(_ icon: NSImage, pixels: Int, points: CGFloat) -> Data {
    let target = NSSize(width: points, height: points)
    guard let rep = NSBitmapImageRep(
        bitmapDataPlanes: nil, pixelsWide: pixels, pixelsHigh: pixels,
        bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
        colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else {
        return Data()
    }
    rep.size = target
    guard let ctx = NSGraphicsContext(bitmapImageRep: rep) else { return Data() }
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = ctx
    icon.draw(in: NSRect(origin: .zero, size: target), from: .zero, operation: .copy, fraction: 1.0)
    NSGraphicsContext.restoreGraphicsState()
    return rep.representation(using: .png, properties: [:]) ?? Data()
}
