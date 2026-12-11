import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

extension NSWindow {
    /// Something that types has the keyboard (a text field or a web page), so single-key
    /// shortcuts like gear shifts leave the key to it.
    var typingHasFocus: Bool {
        guard let responder = firstResponder else { return false }
        if responder is NSText { return true }
        var view = responder as? NSView
        while let current = view {
            if current is WKWebView { return true }
            view = current.superview
        }
        return false
    }
}

// MARK: - Chrome components

struct ChromeLabel: View {
    let title: String
    var glyph: String? = nil
    /// `nil` renders a recessed dark key; a tint renders a lit, filled key.
    var tint: Color? = nil
    /// Rendered right of the title, e.g. `⌘T`.
    var hint: String? = nil
    var hovering: Bool = false

    var body: some View {
        HStack(spacing: 5) {
            if let glyph { Text(glyph).font(Theme.pixel(10, .black)) }
            Text(title.uppercased()).font(Theme.pixel(11, .black)).kerning(1.4).lineLimit(1)
            if let hint {
                Text(hint).font(Theme.pixel(9, .heavy)).kerning(0.5).opacity(0.6)
            }
        }
        .foregroundStyle(tint == nil ? (hovering ? Theme.ink : Theme.inkMuted) : Theme.panelDark)
        .padding(.horizontal, 11)
        .padding(.vertical, 6)
        .pixelBox(
            fill: tint.map { hovering ? $0 : $0.opacity(0.85) } ?? (hovering ? Theme.panel : Theme.panelDark),
            border: tint == nil ? (hovering ? Theme.cyan : Theme.ink.opacity(0.30)) : Theme.ink.opacity(0.85),
            shadowOffset: hovering ? 2 : 4
        )
        // Pressing the key into its own shadow: the whole 3D-bevel trick of the era.
        .offset(x: hovering ? 2 : 0, y: hovering ? 2 : 0)
    }
}

/// Menu-style rendering of a shortcut, so the key cap can advertise itself.
private func shortcutHint(_ shortcut: KeyboardShortcut) -> String {
    var text = ""
    if shortcut.modifiers.contains(.control) { text += "⌃" }
    if shortcut.modifiers.contains(.option) { text += "⌥" }
    if shortcut.modifiers.contains(.shift) { text += "⇧" }
    if shortcut.modifiers.contains(.command) { text += "⌘" }
    switch shortcut.key.character {
    case "\u{1b}": return text + "ESC"
    case " ": return text + "SPACE"
    default: return text + String(shortcut.key.character).uppercased()
    }
}

struct ChromeButton: View {
    let title: String
    var glyph: String? = nil
    var tint: Color? = nil
    var shortcut: KeyboardShortcut? = nil
    let action: () -> Void

    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            ChromeLabel(
                title: title,
                glyph: glyph,
                tint: tint,
                hint: shortcut.map(shortcutHint),
                hovering: hovering
            )
        }
        .buttonStyle(.plain)
        .keyboardShortcut(shortcut)
        .onHover { hovering = $0 }
    }
}

/// How a listed peripheral relates to this app.
enum DeviceLink {
    /// Advertising, nothing holds it here.
    case available
    /// The system has a link, owned by another process — we cannot release it.
    case heldByOther
    /// This app owns the link, so the row disconnects.
    case mine

    var accent: Color {
        switch self {
        case .available: return Theme.lime
        case .heldByOther: return Theme.amber
        case .mine: return Theme.cyan
        }
    }

    var glyph: String {
        switch self {
        case .available: return "·"
        case .heldByOther: return "◈"
        case .mine: return "◆"
        }
    }

    var label: String {
        switch self {
        case .available: return "[ CONNECT ]"
        case .heldByOther: return "[ IN USE · CONNECT ]"
        case .mine: return "[ DISCONNECT ]"
        }
    }

    var hoverGlyph: String { self == .mine ? "✕" : "▶" }
}

struct DeviceRow: View {
    let name: String
    let link: DeviceLink
    /// Maker and firmware, once the device has said.
    var detail: String? = nil
    let action: () -> Void

    @State private var hovering = false

    var body: some View {
        let accent = link.accent
        return Button(action: action) {
            HStack(spacing: 8) {
                Text(hovering ? link.hoverGlyph : link.glyph)
                    .font(Theme.pixel(11, .black))
                    .foregroundStyle(accent)
                VStack(alignment: .leading, spacing: 1) {
                    Text(name.uppercased()).font(Theme.pixel(11, .heavy)).kerning(0.8).foregroundStyle(Theme.ink)
                    if let detail, !detail.isEmpty {
                        Text(detail.uppercased()).font(Theme.pixel(8, .heavy)).kerning(0.6).foregroundStyle(Theme.inkFaint)
                    }
                }
                Spacer(minLength: 8)
                Text(link.label)
                    .font(Theme.pixel(9, .black)).kerning(1)
                    .foregroundStyle(hovering ? accent : (link == .available ? Theme.inkFaint : accent.opacity(0.75)))
            }
            .padding(.horizontal, 9)
            .padding(.vertical, 7)
            .background(Rectangle().fill(hovering ? Theme.panel : Color.black.opacity(0.35)))
            .overlay(Rectangle().strokeBorder(hovering ? accent : (link == .available ? Theme.ink.opacity(0.18) : accent.opacity(0.45)), lineWidth: 2))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}
/// A minimized field: still a live readout, just small. Clicking restores it while
/// Customize is on.
struct MinimizedChip: View {
    let id: PanelID
    let content: PanelContent
    let restorable: Bool
    let onRestore: () -> Void
    /// While customizing, a ✕ on the chip removes the panel entirely.
    var onRemove: (() -> Void)? = nil

    @State private var hovering = false

    var body: some View {
        HStack(spacing: 5) {
            Text(restorable && hovering ? "▲" : id.glyph).font(Theme.pixel(9, .black))
            Text(content.title.uppercased()).font(Theme.pixel(9, .black)).kerning(1.2)
            Text(content.value)
                .font(Theme.pixel(12, .black))
                .foregroundStyle(Theme.ink)
                .phosphor(id.tint, radius: 5)
            if !content.unit.isEmpty {
                Text(content.unit.uppercased()).font(Theme.pixel(8, .heavy))
            }
            if restorable, let onRemove {
                Text("✕")
                    .font(Theme.pixel(9, .black))
                    .foregroundStyle(Theme.panelDark)
                    .frame(width: 14, height: 12)
                    .background(Rectangle().fill(id.tint))
                    .contentShape(Rectangle())
                    .highPriorityGesture(TapGesture().onEnded(onRemove))
                    .help("Remove (bring it back from Removed ▾)")
            }
        }
        .foregroundStyle(id.tint)
        .padding(.horizontal, 8)
        .padding(.vertical, 5)
        .background(Rectangle().fill(Color.black.opacity(0.72)))
        .overlay(Rectangle().strokeBorder(id.tint.opacity(hovering && restorable ? 1 : 0.6), lineWidth: 2))
        .contentShape(Rectangle())
        .onTapGesture { if restorable { onRestore() } }
        .onHover { inside in
            hovering = inside
            guard restorable else { return }
            if inside { NSCursor.pointingHand.push() } else { NSCursor.pop() }
        }
    }
}

/// The TRAINPANE mark, with color channels misregistered the way a cheap CRT rendered big type.
struct Wordmark: View {
    var size: CGFloat = 21

    var body: some View {
        let font = Theme.pixel(size, .black)
        let shift = max(size / 10, 1)
        ZStack(alignment: .leading) {
            Text("TRAINPANE").font(font).kerning(size / 8).foregroundStyle(Theme.cyan).offset(x: -shift, y: -shift)
            Text("TRAINPANE").font(font).kerning(size / 8).foregroundStyle(Theme.magenta).offset(x: shift, y: shift)
            Text("TRAINPANE").font(font).kerning(size / 8).foregroundStyle(Theme.ink)
        }
    }
}

// MARK: - Toolbar

/// The keys, in a box that floats over the panel canvas. It drags anywhere by its grip and
/// turns between a row and a column, so panels can use the whole window. Its position is
/// stored as a fraction of the room left around it, so a toolbar pushed against an edge
/// stays there when the window resizes or keys come and go, and it can never leave the
/// canvas: losing it would lose every control.
struct MovableToolbar<Content: View>: View {
    @Binding var state: ToolbarState
    let canvas: CGSize
    @ViewBuilder var content: (_ vertical: Bool) -> Content

    @GestureState private var drag: CGSize = .zero
    @State private var size: CGSize = .zero

    private var room: CGSize {
        CGSize(width: max(canvas.width - size.width, 0), height: max(canvas.height - size.height, 0))
    }

    var body: some View {
        let origin = CGPoint(
            x: min(max(state.x * room.width + drag.width, 0), room.width),
            y: min(max(state.y * room.height + drag.height, 0), room.height)
        )
        let layout = state.vertical
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 8))
            : AnyLayout(HStackLayout(spacing: 10))
        layout {
            grip
            content(state.vertical)
        }
        .padding(8)
        .pixelBox(fill: Theme.panelDark.opacity(0.94), border: Theme.ink.opacity(0.30), bevel: false)
        .fixedSize()
        .background(GeometryReader { geo in
            Color.clear
                .onAppear { size = geo.size }
                .onChange(of: geo.size) { size = $0 }
        })
        .offset(x: origin.x, y: origin.y)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private var grip: some View {
        HStack(spacing: 6) {
            HStack(spacing: 6) {
                Text("⣿").font(Theme.pixel(12, .black)).foregroundStyle(Theme.inkMuted)
                Wordmark(size: 13)
            }
            .padding(.vertical, 4)
            .contentShape(Rectangle())
            .gesture(moveGesture)
            .onHover { inside in if inside { NSCursor.openHand.push() } else { NSCursor.pop() } }
            .help("Drag to move the toolbar")
            ToolbarTurnKey(vertical: state.vertical) { state.vertical.toggle() }
        }
    }

    private var moveGesture: some Gesture {
        let start = CGPoint(x: state.x * room.width, y: state.y * room.height)
        return DragGesture(coordinateSpace: .global)
            .updating($drag) { value, storage, _ in storage = value.translation }
            .onEnded { value in
                let room = self.room
                state.x = room.width > 0 ? min(max((start.x + value.translation.width) / room.width, 0), 1) : 0
                state.y = room.height > 0 ? min(max((start.y + value.translation.height) / room.height, 0), 1) : 0
            }
    }
}

/// Stands the toolbar up as a column, or lays it back down as a row.
private struct ToolbarTurnKey: View {
    let vertical: Bool
    let action: () -> Void

    @State private var hovering = false

    var body: some View {
        Text(vertical ? "⇄" : "⇅")
            .font(Theme.pixel(11, .black))
            .foregroundStyle(hovering ? Theme.panelDark : Theme.inkMuted)
            .frame(width: 18, height: 18)
            .background(Rectangle().fill(hovering ? Theme.cyan : Color.black.opacity(0.35)))
            .overlay(Rectangle().strokeBorder(hovering ? Theme.cyan : Theme.ink.opacity(0.25), lineWidth: 1))
            .contentShape(Rectangle())
            .onTapGesture(perform: action)
            .onHover { hovering = $0 }
            .help(vertical ? "Lay the toolbar down as a row" : "Stand the toolbar up as a column")
    }
}

/// The rule between the toolbar's workout keys and its app keys.
struct ToolbarDivider: View {
    let vertical: Bool

    var body: some View {
        Rectangle()
            .fill(Theme.ink.opacity(0.18))
            .frame(width: vertical ? nil : 2, height: vertical ? 2 : 22)
            .frame(maxWidth: vertical ? .infinity : nil)
            .padding(vertical ? .vertical : .horizontal, 2)
    }
}

/// Hides chrome without removing it, so a popover can still anchor to a key the moment
/// overlay mode ends (a finished workout opens Push ▾ that way).
struct ChromeVisibility: ViewModifier {
    let hidden: Bool

    func body(content: Content) -> some View {
        content
            .opacity(hidden ? 0 : 1)
            .allowsHitTesting(!hidden)
    }
}
