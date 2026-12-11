import AppKit
// Renders the app icon at every size the apps and site use, as PNGs named <size>.png:
// the drawing fitted into a transparent square with a 4% margin. Run by make-icons.sh.
// usage: swift scripts/make-icons.swift <source.png> <outdir>
let args = CommandLine.arguments
let source = NSImage(contentsOfFile: args[1])!
let rep = source.representations.first as! NSBitmapImageRep
let w = rep.pixelsWide, h = rep.pixelsHigh
// Corner alpha: is the background transparent?
print("source", w, "x", h, "corner alpha", rep.colorAt(x: 0, y: 0)!.alphaComponent, rep.colorAt(x: w - 1, y: h - 1)!.alphaComponent)
let out = args[2]
func render(_ size: Int, _ name: String) {
    let canvas = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4,
                                  hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: canvas)
    NSGraphicsContext.current!.imageInterpolation = .high
    // Fit the drawing in a square with a small margin, keeping its proportions.
    let margin = CGFloat(size) * 0.04
    let box = CGFloat(size) - 2 * margin
    let scale = min(box / CGFloat(w), box / CGFloat(h))
    let dw = CGFloat(w) * scale, dh = CGFloat(h) * scale
    rep.draw(in: NSRect(x: (CGFloat(size) - dw) / 2, y: (CGFloat(size) - dh) / 2, width: dw, height: dh),
             from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil)
    NSGraphicsContext.restoreGraphicsState()
    try! canvas.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: "\(out)/\(name)"))
}
for size in [16, 24, 32, 48, 64, 128, 256, 512, 1024] { render(size, "\(size).png") }
