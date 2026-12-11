import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

/// Live delta from an in-flight resize drag: a scale change plus the paired center shift
/// that keeps the opposite edge fixed. Used by `MovablePanel`'s anchored resize: the
/// grabbed edge tracks the cursor while the opposite edge stays put.
private struct ResizeLive: Equatable {
    var dScale: CGSize = .zero
    var dCenter: CGSize = .zero
}

private enum ResizeEdge {
    case top, bottom, leading, trailing
    case topLeading, topTrailing, bottomLeading, bottomTrailing

    /// `scale` is the tile's current committed scale factor, `base` its unscaled size.
    func live(for translation: CGSize, base: CGSize, scale: CGSize) -> ResizeLive {
        let bw = max(base.width, 1)
        let bh = max(base.height, 1)
        var hs: CGFloat = 0
        var vs: CGFloat = 0
        switch self {
        case .leading, .topLeading, .bottomLeading: hs = -1
        case .trailing, .topTrailing, .bottomTrailing: hs = 1
        default: break
        }
        switch self {
        case .top, .topLeading, .topTrailing: vs = -1
        case .bottom, .bottomLeading, .bottomTrailing: vs = 1
        default: break
        }
        // Anchored resize: the grabbed edge tracks the cursor (1x) while the opposite
        // edge stays fixed, so the center shifts by half the applied size change.
        let rawDX = hs * translation.width / bw
        let rawDY = vs * translation.height / bh
        let appliedDX = clampScale(scale.width + rawDX) - scale.width
        let appliedDY = clampScale(scale.height + rawDY) - scale.height
        return ResizeLive(
            dScale: CGSize(width: rawDX, height: rawDY),
            dCenter: CGSize(width: hs * appliedDX * bw / 2, height: vs * appliedDY * bh / 2)
        )
    }

    var cursor: NSCursor {
        switch self {
        case .leading, .trailing: return .resizeLeftRight
        case .top, .bottom: return .resizeUpDown
        case .topLeading, .topTrailing, .bottomLeading, .bottomTrailing: return .crosshair
        }
    }
}

// MARK: - Movable panel (unified container)

/// Reports each expanded movable panel's on-screen frame (window-root coords, y-down) so
/// `PassThroughContentView` can treat every panel — telemetry or extra — as an
/// interactive region in transparent overlay mode through one path.
struct PanelFrameKey: PreferenceKey {
    static var defaultValue: [CGRect] = []
    static func reduce(value: inout [CGRect], nextValue: () -> [CGRect]) { value += nextValue() }
}

/// Declarative description of a movable box's chrome. The container turns this into a
/// title bar with the right accessories and enables the requested interactions. This is
/// the "simple interface": describe the box, get all the generic behaviour.
struct PanelConfig {
    let title: String
    let glyph: String
    let tint: Color
    /// Unscaled reference size. `width` fixes the box width; `height` is the layout height
    /// when `fixedSize` is true, and is always the resize-normalisation reference.
    var baseSize: CGSize = PanelMetrics.size
    /// Fixed box (telemetry tiles) vs. content-driven height (text / custom panels).
    var fixedSize: Bool = false
    var resizable: Bool = true
    /// Collapses into the minimized bar (telemetry). Extras use `closable` instead.
    var minimizable: Bool = false
    /// Next to minimize while customizing: takes the panel off the canvas entirely, into
    /// the Removed list. Needs `onRemove`.
    var removable: Bool = false
    var closable: Bool = false
    var toggle: PanelToggle? = nil
    var nudge: PanelNudge? = nil
    var segments: PanelSegments? = nil
    var peek: ClockPeek? = nil
    /// Dropdown sections hung below the box. Any panel can carry them; an empty list
    /// draws nothing.
    var sections: [PanelSection] = []
}

/// The one container every movable panel uses. Owns geometry (move / resize / scale),
/// customize chrome, transparent-mode legibility, minimize / close, and pass-through
/// frame reporting. Content is injected: text panels use `PanelReadout`, custom panels
/// (the web browser) supply their own view.
struct MovablePanel<Content: View>: View {
    @Binding var geometry: PanelState
    let canvas: CGSize
    let customizing: Bool
    let config: PanelConfig
    var onClose: (() -> Void)? = nil
    var onRemove: (() -> Void)? = nil
    @ViewBuilder var content: () -> Content

    @GestureState private var dragOffset: CGSize = .zero
    @GestureState private var resizeLive = ResizeLive()
    @GestureState private var pinchScale: CGFloat = 1
    /// Which of `config.sections` are expanded, by section id.
    @State private var openSections: Set<String> = []

    private var baseSize: CGSize { config.baseSize }
    /// A compact corner control (minimize or close) occupies the title bar's trailing end.
    private var hasCornerControl: Bool { config.closable || (config.minimizable && customizing) }
    /// While customizing, a telemetry panel shows both minimize and remove.
    private var hasRemoveControl: Bool { !config.closable && config.removable && customizing }

    var body: some View {
        let scaleX = clampScale((geometry.scaleX + resizeLive.dScale.width) * pinchScale)
        let scaleY = clampScale((geometry.scaleY + resizeLive.dScale.height) * pinchScale)
        let center = CGPoint(
            x: geometry.x * canvas.width + resizeLive.dCenter.width,
            y: geometry.y * canvas.height + resizeLive.dCenter.height
        )
        let chromed = box
            // Hung off the bottom edge as an overlay so opening a section never changes
            // the box's layout size: the panel stays where it was put.
            .overlay(alignment: .bottom) {
                if !config.sections.isEmpty {
                    sectionsDropdown.alignmentGuide(.bottom) { $0[.top] }
                }
            }
            .overlay { if customizing && config.resizable { resizeHandles } }
            .overlay { if customizing && config.resizable { cornerGrips } }
            // Accessories layer above the resize handles on purpose: the top hit areas
            // cover the title strip, so a control below them would never receive a click.
            .overlay(alignment: .topTrailing) { cornerControl.padding(3) }
            .scaleEffect(x: scaleX, y: scaleY)
            .background(GeometryReader { geo in
                Color.clear.preference(key: PanelFrameKey.self, value: [geo.frame(in: .global)])
            })
            .position(x: center.x + dragOffset.width, y: center.y + dragOffset.height)
        if customizing {
            chromed.gesture(moveGesture).simultaneousGesture(pinchGesture)
        } else {
            chromed
        }
    }

    private var box: some View {
        VStack(alignment: .leading, spacing: 0) {
            titleBar
            content()
                .frame(maxWidth: .infinity, maxHeight: config.fixedSize ? .infinity : nil, alignment: .leading)
        }
        .frame(width: baseSize.width, height: config.fixedSize ? baseSize.height : nil, alignment: .leading)
        .background(cardBackground)
        .overlay(Scanlines())
        .overlay(Rectangle().strokeBorder(config.tint, lineWidth: customizing ? 3 : 2))
        .overlay { if customizing { Rectangle().strokeBorder(Theme.ink, style: StrokeStyle(lineWidth: 1, dash: [3, 3])) } }
        .background(Rectangle().fill(Color.black.opacity(0.7)).offset(x: 5, y: 5))
        .contentShape(Rectangle())
    }

    private var titleBar: some View {
        HStack(spacing: 4) {
            Text(config.glyph).font(Theme.pixel(9, .black))
            Text(config.title.uppercased()).font(Theme.pixel(9, .black)).kerning(1.6).lineLimit(1)
            Spacer(minLength: 0)
            if let nudge = config.nudge {
                chip("−", action: nudge.decrement)
                chip("+", action: nudge.increment)
            }
            if let segments = config.segments {
                HStack(spacing: 0) {
                    ForEach(Array(segments.labels.enumerated()), id: \.offset) { index, label in
                        chip(label, lit: index == segments.selected) { segments.select(index) }
                    }
                }
            }
            if let peek = config.peek { peekChip(peek) }
            if let toggle = config.toggle { toggleChip(toggle) }
            // Reserve the corner control's slot so the title never runs under it; the real
            // control is drawn later, above the resize handles.
            if hasCornerControl { Color.clear.frame(width: 16, height: 13) }
            if hasRemoveControl { Color.clear.frame(width: 16, height: 13) }
        }
        .foregroundStyle(Theme.panelDark)
        .padding(.horizontal, 7)
        .padding(.vertical, 3)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Rectangle().fill(config.tint))
        .contentShape(Rectangle())
    }

    private var sectionsDropdown: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(config.sections) { section in
                PanelSectionView(
                    section: section,
                    tint: config.tint,
                    isOpen: openSections.contains(section.id),
                    toggle: {
                        if openSections.contains(section.id) { openSections.remove(section.id) } else { openSections.insert(section.id) }
                    }
                )
            }
        }
        .frame(width: baseSize.width)
        .background(Rectangle().fill(Theme.panelDark))
        .overlay(Rectangle().strokeBorder(config.tint, lineWidth: 2))
        .background(Rectangle().fill(Color.black.opacity(0.7)).offset(x: 5, y: 5))
        // Outside the box's own frame, so it reports its own region for overlay-mode hit
        // testing; otherwise clicks on an open list would fall through to the desktop.
        .background(GeometryReader { geo in
            Color.clear.preference(key: PanelFrameKey.self, value: [geo.frame(in: .global)])
        })
    }

    private var cardBackground: some View {
        Rectangle()
            .fill(LinearGradient(colors: [Theme.panel, Theme.panelDark], startPoint: .top, endPoint: .bottom))
            .overlay(Rectangle().fill(config.tint.opacity(0.10)))
    }

    @ViewBuilder
    private var cornerControl: some View {
        if config.closable {
            iconControl("✕") { onClose?() }
        } else if customizing && (config.minimizable || config.removable) {
            HStack(spacing: 4) {
                if config.minimizable {
                    iconControl("▁") { geometry = geometry.minimizedInPlace() }.help("Minimize")
                }
                if config.removable {
                    iconControl("✕") { onRemove?() }.help("Remove (bring it back from Removed ▾)")
                }
            }
        }
    }

    private func iconControl(_ glyph: String, action: @escaping () -> Void) -> some View {
        Text(glyph)
            .font(Theme.pixel(9, .black))
            .foregroundStyle(Theme.panelDark)
            .frame(width: 16, height: 13)
            .background(Rectangle().fill(config.tint))
            .overlay(Rectangle().strokeBorder(Theme.panelDark.opacity(0.55), lineWidth: 1))
            .contentShape(Rectangle())
            .highPriorityGesture(TapGesture().onEnded(action))
            .onHover { inside in if inside { NSCursor.pointingHand.push() } else { NSCursor.pop() } }
    }

    private func chip(_ glyph: String, lit: Bool = false, action: @escaping () -> Void) -> some View {
        Text(glyph)
            .font(Theme.pixel(8, .black))
            .foregroundStyle(lit ? Theme.panelDark : Theme.ink)
            .frame(minWidth: 14)
            .padding(.horizontal, glyph.count > 1 ? 4 : 0)
            .padding(.vertical, 2)
            .background(Rectangle().fill(lit ? Theme.lime : Color.black.opacity(0.35)))
            .overlay(Rectangle().strokeBorder(Theme.panelDark.opacity(0.55), lineWidth: 1))
            .contentShape(Rectangle())
            .highPriorityGesture(TapGesture().onEnded(action))
            .onHover { inside in if inside { NSCursor.pointingHand.push() } else { NSCursor.pop() } }
    }

    /// Lit and showing for as long as the pointer is held down on it; letting go, wherever
    /// the pointer has wandered, hides again.
    private func peekChip(_ peek: ClockPeek) -> some View {
        Text(peek.held ? "◉ SHOW" : "○ SHOW")
            .font(Theme.pixel(8, .black)).kerning(0.5)
            .foregroundStyle(peek.held ? Theme.panelDark : Theme.ink)
            .padding(.horizontal, 5)
            .padding(.vertical, 2)
            .background(Rectangle().fill(peek.held ? Theme.lime : Color.black.opacity(0.35)))
            .overlay(Rectangle().strokeBorder(Theme.panelDark.opacity(0.55), lineWidth: 1))
            .contentShape(Rectangle())
            .highPriorityGesture(
                DragGesture(minimumDistance: 0)
                    .onChanged { _ in if !peek.held { peek.hold(true) } }
                    .onEnded { _ in peek.hold(false) }
            )
            .onHover { inside in if inside { NSCursor.pointingHand.push() } else { NSCursor.pop() } }
            .help("Hold to show the time and distance left")
    }

    private func toggleChip(_ toggle: PanelToggle) -> some View {
        Text(toggle.isOn ? "◉ ON" : "○ OFF")
            .font(Theme.pixel(8, .black)).kerning(0.5)
            .foregroundStyle(toggle.isOn ? Theme.panelDark : Theme.ink)
            .padding(.horizontal, 5)
            .padding(.vertical, 2)
            .background(Rectangle().fill(toggle.isOn ? Theme.lime : Color.black.opacity(0.35)))
            .overlay(Rectangle().strokeBorder(Theme.panelDark.opacity(0.55), lineWidth: 1))
            .contentShape(Rectangle())
            .highPriorityGesture(TapGesture().onEnded { toggle.action() })
            .onHover { inside in if inside { NSCursor.pointingHand.push() } else { NSCursor.pop() } }
    }

    private var resizeHandles: some View {
        // Shown only in customize mode, so every edge and corner handle is live at once;
        // fat edges keep them easy to grab without the panel content getting in the way.
        ZStack {
            resizeHandle(.top)
            resizeHandle(.bottom)
            resizeHandle(.leading)
            resizeHandle(.trailing)
            resizeHandle(.topLeading)
            resizeHandle(.topTrailing)
            resizeHandle(.bottomLeading)
            resizeHandle(.bottomTrailing)
        }
    }

    /// The squares that show where to resize from, each a corner handle of its own: the top
    /// pair sits below the title bar, out of the close key's way, so the corner handles
    /// proper don't reach them.
    private var cornerGrips: some View {
        ZStack {
            grip(.topLeading)
            grip(.topTrailing)
            grip(.bottomLeading)
            grip(.bottomTrailing)
        }
        // Each 8-point square sits 4 in from the side and 26 down from the top (4 up from
        // the bottom), centred in a 20-point hit area.
        .padding(EdgeInsets(top: 20, leading: -2, bottom: -2, trailing: -2))
    }

    private func grip(_ edge: ResizeEdge) -> some View {
        let alignment: Alignment
        switch edge {
        case .topLeading: alignment = .topLeading
        case .topTrailing: alignment = .topTrailing
        case .bottomLeading: alignment = .bottomLeading
        default: alignment = .bottomTrailing
        }
        return Rectangle()
            .fill(Theme.ink)
            .overlay(Rectangle().strokeBorder(Theme.panelDark, lineWidth: 1))
            .frame(width: 8, height: 8)
            .frame(width: 20, height: 20)
            .contentShape(Rectangle())
            .highPriorityGesture(resizeGesture(edge))
            .onHover { inside in if inside { edge.cursor.push() } else { NSCursor.pop() } }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: alignment)
    }

    private func resizeHandle(_ edge: ResizeEdge) -> some View {
        let edgeThickness: CGFloat = 12
        let cornerSide: CGFloat = 20
        let handle = Color.clear
            .contentShape(Rectangle())
            .highPriorityGesture(resizeGesture(edge))
            .onHover { inside in if inside { edge.cursor.push() } else { NSCursor.pop() } }
        switch edge {
        case .top:
            return handle.frame(height: edgeThickness).frame(maxHeight: .infinity, alignment: .top)
        case .bottom:
            return handle.frame(height: edgeThickness).frame(maxHeight: .infinity, alignment: .bottom)
        case .leading:
            return handle.frame(width: edgeThickness).frame(maxWidth: .infinity, alignment: .leading)
        case .trailing:
            return handle.frame(width: edgeThickness).frame(maxWidth: .infinity, alignment: .trailing)
        case .topLeading:
            return handle.frame(width: cornerSide, height: cornerSide).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        case .topTrailing:
            return handle.frame(width: cornerSide, height: cornerSide).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing)
        case .bottomLeading:
            return handle.frame(width: cornerSide, height: cornerSide).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .bottomLeading)
        case .bottomTrailing:
            return handle.frame(width: cornerSide, height: cornerSide).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .bottomTrailing)
        }
    }

    private var moveGesture: some Gesture {
        let cx = geometry.x * canvas.width
        let cy = geometry.y * canvas.height
        return DragGesture()
            .updating($dragOffset) { value, storage, _ in storage = value.translation }
            .onEnded { value in
                geometry = PanelState(
                    x: clamp01((cx + value.translation.width) / canvas.width),
                    y: clamp01((cy + value.translation.height) / canvas.height),
                    scaleX: geometry.scaleX, scaleY: geometry.scaleY, minimized: geometry.minimized,
                    chipX: geometry.chipX, chipY: geometry.chipY
                )
            }
    }

    private func resizeGesture(_ edge: ResizeEdge) -> some Gesture {
        let scale = CGSize(width: geometry.scaleX, height: geometry.scaleY)
        return DragGesture(coordinateSpace: .global)
            .updating($resizeLive) { value, storage, _ in storage = edge.live(for: value.translation, base: baseSize, scale: scale) }
            .onEnded { value in
                let live = edge.live(for: value.translation, base: baseSize, scale: scale)
                geometry = PanelState(
                    x: clamp01((geometry.x * canvas.width + live.dCenter.width) / canvas.width),
                    y: clamp01((geometry.y * canvas.height + live.dCenter.height) / canvas.height),
                    scaleX: clampScale(geometry.scaleX + live.dScale.width),
                    scaleY: clampScale(geometry.scaleY + live.dScale.height),
                    minimized: geometry.minimized,
                    chipX: geometry.chipX, chipY: geometry.chipY
                )
            }
    }

    private var pinchGesture: some Gesture {
        MagnificationGesture()
            .updating($pinchScale) { value, storage, _ in storage = value }
            .onEnded { value in
                geometry = PanelState(
                    x: geometry.x, y: geometry.y,
                    scaleX: clampScale(geometry.scaleX * value),
                    scaleY: clampScale(geometry.scaleY * value),
                    minimized: geometry.minimized,
                    chipX: geometry.chipX, chipY: geometry.chipY
                )
            }
    }
}

/// Text-display body for a movable panel: the big value, its unit, an optional detail
/// line, and an optional progress bar. The title bar is the container's; this is only the
/// interior, so any panel that's "just a readout" reuses it.
struct PanelReadout: View {
    let content: PanelContent
    let tint: Color

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .firstTextBaseline, spacing: 5) {
                Text(content.value)
                    .font(Theme.pixel(36, .black))
                    .foregroundStyle(Theme.ink)
                    .phosphor(tint, radius: 7)
                    .lineLimit(1)
                    .minimumScaleFactor(0.55)
                if !content.unit.isEmpty {
                    Text(content.unit.uppercased()).font(Theme.pixel(11, .heavy)).foregroundStyle(tint)
                }
                Spacer(minLength: 0)
                if let clock = content.clock {
                    VStack(alignment: .trailing, spacing: 1) {
                        Text(clock.label.uppercased())
                            .font(Theme.pixel(8, .heavy)).kerning(1)
                            .foregroundStyle(tint)
                        Text(clock.value)
                            .font(Theme.pixel(20, .black))
                            .foregroundStyle(Theme.ink)
                            .phosphor(tint, radius: 5)
                    }
                    .lineLimit(1)
                    .fixedSize()
                }
            }
            .padding(.horizontal, 9)
            .frame(maxHeight: .infinity)
            if !content.detail.isEmpty {
                Text(content.detail.uppercased())
                    .font(Theme.pixel(9, .heavy)).kerning(1.1)
                    .foregroundStyle(Theme.inkMuted)
                    .lineLimit(1)
                    .minimumScaleFactor(0.6)
                    .padding(.horizontal, 9)
                    .padding(.bottom, 7)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
        .overlay(alignment: .bottomLeading) {
            if let progress = content.progress {
                GeometryReader { geo in
                    Rectangle()
                        .fill(tint)
                        .frame(width: geo.size.width * min(max(progress, 0), 1), height: 3)
                        .frame(maxHeight: .infinity, alignment: .bottom)
                }
            }
        }
    }
}

/// One dropdown section: a clickable strip (title, summary, ▸/▾) and, when open, its rows.
/// A long list scrolls inside a capped height and keeps the current row in view.
private struct PanelSectionView: View {
    let section: PanelSection
    let tint: Color
    let isOpen: Bool
    let toggle: () -> Void

    private static let rowHeight: CGFloat = 17
    private static let maxVisibleRows = 8

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
            if isOpen { rows }
        }
    }

    private var header: some View {
        HStack(spacing: 5) {
            Text(isOpen ? "▾" : "▸").font(Theme.pixel(9, .black)).foregroundStyle(tint)
            Text(section.title.uppercased()).font(Theme.pixel(9, .black)).kerning(1.4).foregroundStyle(Theme.ink)
            Spacer(minLength: 0)
            if !section.summary.isEmpty {
                Text(section.summary.uppercased()).font(Theme.pixel(9, .heavy)).kerning(1).foregroundStyle(Theme.inkMuted)
            }
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 4)
        .contentShape(Rectangle())
        .highPriorityGesture(TapGesture().onEnded(toggle))
        .onHover { inside in if inside { NSCursor.pointingHand.push() } else { NSCursor.pop() } }
    }

    private var rows: some View {
        let visible = min(section.rows.count, Self.maxVisibleRows)
        return ScrollViewReader { proxy in
            ScrollView(.vertical, showsIndicators: section.rows.count > Self.maxVisibleRows) {
                VStack(spacing: 0) {
                    ForEach(section.rows) { row in
                        rowView(row).id(row.id)
                    }
                }
            }
            .frame(height: CGFloat(visible) * Self.rowHeight + 4)
            .onAppear { scrollToCurrent(proxy) }
            .onChange(of: section.rows.first { $0.state == .current }?.id) { _ in scrollToCurrent(proxy) }
        }
        .overlay(alignment: .top) { Rectangle().fill(tint.opacity(0.5)).frame(height: 1) }
    }

    private func scrollToCurrent(_ proxy: ScrollViewProxy) {
        guard let current = section.rows.first(where: { $0.state == .current }) else { return }
        proxy.scrollTo(current.id, anchor: .center)
    }

    private func rowView(_ row: PanelSectionRow) -> some View {
        let current = row.state == .current
        let color: Color = current ? Theme.panelDark : row.state == .done ? Theme.inkFaint : Theme.ink
        return HStack(spacing: 6) {
            Text(row.state == .done ? "✓" : current ? "▶" : "·")
                .frame(width: 9, alignment: .leading)
            Text(row.label.uppercased()).lineLimit(1)
            Spacer(minLength: 4)
            Text(row.value.uppercased()).lineLimit(1)
        }
        .font(Theme.pixel(9, .heavy))
        .kerning(0.8)
        .foregroundStyle(color)
        .padding(.horizontal, 8)
        .frame(height: Self.rowHeight)
        .background(Rectangle().fill(current ? tint : Color.clear))
    }
}
