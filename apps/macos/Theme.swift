import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

func clampScale(_ value: CGFloat) -> CGFloat { min(max(value, 0.5), 3.0) }
func clamp01(_ value: CGFloat) -> CGFloat { min(max(value, 0.05), 0.95) }

// MARK: - Design system

extension Color {
    init(hex: UInt32) {
        self.init(
            .sRGB,
            red: Double((hex >> 16) & 0xFF) / 255,
            green: Double((hex >> 8) & 0xFF) / 255,
            blue: Double(hex & 0xFF) / 255,
            opacity: 1
        )
    }
}

enum Theme {
    // Synthwave CRT palette: everything sits on near-black with saturated phosphor accents.
    static let void = Color(hex: 0x08041A)
    static let deep = Color(hex: 0x14082E)
    static let panel = Color(hex: 0x1B0B3B)
    static let panelDark = Color(hex: 0x0E0524)
    static let magenta = Color(hex: 0xFF2E88)
    static let cyan = Color(hex: 0x25E5FF)
    static let lime = Color(hex: 0x7CFF3B)
    static let amber = Color(hex: 0xFFC42E)
    static let violet = Color(hex: 0xB06CFF)
    static let accent = magenta
    static let ink = Color(hex: 0xF3EBFF)
    static let inkMuted = Color(hex: 0xF3EBFF).opacity(0.62)
    static let inkFaint = Color(hex: 0xF3EBFF).opacity(0.36)
    static let bevelLight = Color.white.opacity(0.22)
    static let bevelDark = Color.black.opacity(0.55)

    /// Bitmap-era type: the system monospaced face is the closest built-in match.
    static func pixel(_ size: CGFloat, _ weight: Font.Weight = .bold) -> Font {
        .system(size: size, weight: weight, design: .monospaced)
    }
}

/// Hard 1px-style offset shadow. No blur — pixels do not feather.
private struct PixelBox: ViewModifier {
    let fill: Color
    let border: Color
    var borderWidth: CGFloat = 2
    var shadowOffset: CGFloat = 4
    var bevel = true

    func body(content: Content) -> some View {
        content
            .background(Rectangle().fill(fill))
            .overlay { if bevel { BevelEdges() } }
            .overlay(Rectangle().strokeBorder(border, lineWidth: borderWidth))
            .background(Rectangle().fill(Color.black.opacity(0.65)).offset(x: shadowOffset, y: shadowOffset))
    }
}

/// Chiseled arcade edge: lit top/left, shaded bottom/right.
private struct BevelEdges: View {
    var body: some View {
        ZStack {
            VStack(spacing: 0) {
                Rectangle().fill(Theme.bevelLight).frame(height: 2)
                Spacer(minLength: 0)
                Rectangle().fill(Theme.bevelDark).frame(height: 2)
            }
            HStack(spacing: 0) {
                Rectangle().fill(Theme.bevelLight).frame(width: 2)
                Spacer(minLength: 0)
                Rectangle().fill(Theme.bevelDark).frame(width: 2)
            }
        }
        .allowsHitTesting(false)
    }
}

/// Horizontal CRT raster lines.
struct Scanlines: View {
    var spacing: CGFloat = 3
    var opacity: Double = 0.20

    var body: some View {
        Canvas { context, size in
            var path = Path()
            var y: CGFloat = 0
            while y < size.height {
                path.addRect(CGRect(x: 0, y: y, width: size.width, height: 1))
                y += spacing
            }
            context.fill(path, with: .color(.black.opacity(opacity)))
        }
        .allowsHitTesting(false)
        .blendMode(.multiply)
    }
}

/// Single-pixel graph-paper lattice.
struct PixelGrid: View {
    var step: CGFloat = 24
    var color: Color = Theme.magenta.opacity(0.12)

    var body: some View {
        Canvas { context, size in
            var path = Path()
            var x: CGFloat = 0
            while x < size.width {
                path.addRect(CGRect(x: x, y: 0, width: 1, height: size.height))
                x += step
            }
            var y: CGFloat = 0
            while y < size.height {
                path.addRect(CGRect(x: 0, y: y, width: size.width, height: 1))
                y += step
            }
            context.fill(path, with: .color(color))
        }
        .allowsHitTesting(false)
    }
}

/// The mandatory 1984 backdrop: neon lattice behind raster lines.
struct CRTBackground: View {
    var body: some View {
        ZStack {
            LinearGradient(colors: [Theme.deep, Theme.void], startPoint: .top, endPoint: .bottom)
            PixelGrid()
            Scanlines(spacing: 4, opacity: 0.16)
        }
        .allowsHitTesting(false)
    }
}

extension View {
    func pixelBox(fill: Color, border: Color, borderWidth: CGFloat = 2, shadowOffset: CGFloat = 4, bevel: Bool = true) -> some View {
        modifier(PixelBox(fill: fill, border: border, borderWidth: borderWidth, shadowOffset: shadowOffset, bevel: bevel))
    }

    /// Phosphor bloom around glyphs.
    func phosphor(_ color: Color, radius: CGFloat = 6) -> some View {
        shadow(color: color.opacity(0.75), radius: radius)
    }
}

enum PanelMetrics {
    /// Unscaled panel footprint. Shared with `PassThroughContentView` hit testing,
    /// so panels use a fixed frame rather than sizing to their text.
    static let size = CGSize(width: 216, height: 104)
}
