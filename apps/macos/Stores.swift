import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

enum PanelID: String, CaseIterable, Codable {
    case pace, mileage, incline, power, cadence, heartRate, workout, engine, plan, erg, ftp
}

struct PanelState: Codable {
    var x: CGFloat       // normalized center 0...1
    var y: CGFloat
    var scaleX: CGFloat
    var scaleY: CGFloat
    /// Collapsed out of the canvas into the minimized bar. Position and scale are kept
    /// so restoring puts the panel back exactly where it was.
    var minimized: Bool
    /// Where its minimized chip sits on the canvas (normalized center), once dragged out of
    /// the minimized bar; nil keeps it in the bar.
    var chipX: CGFloat?
    var chipY: CGFloat?

    init(x: CGFloat, y: CGFloat, scaleX: CGFloat = 1, scaleY: CGFloat = 1, minimized: Bool = false,
         chipX: CGFloat? = nil, chipY: CGFloat? = nil) {
        self.x = x; self.y = y; self.scaleX = scaleX; self.scaleY = scaleY
        self.minimized = minimized
        self.chipX = chipX; self.chipY = chipY
    }

    private enum CodingKeys: String, CodingKey { case x, y, scaleX, scaleY, scale, minimized, chipX, chipY }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        x = try c.decode(CGFloat.self, forKey: .x)
        y = try c.decode(CGFloat.self, forKey: .y)
        // Migrate v1 layouts that stored a single uniform `scale`.
        if let sx = try c.decodeIfPresent(CGFloat.self, forKey: .scaleX),
           let sy = try c.decodeIfPresent(CGFloat.self, forKey: .scaleY) {
            scaleX = sx; scaleY = sy
        } else {
            let s = try c.decodeIfPresent(CGFloat.self, forKey: .scale) ?? 1
            scaleX = s; scaleY = s
        }
        minimized = try c.decodeIfPresent(Bool.self, forKey: .minimized) ?? false
        chipX = try c.decodeIfPresent(CGFloat.self, forKey: .chipX)
        chipY = try c.decodeIfPresent(CGFloat.self, forKey: .chipY)
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(x, forKey: .x)
        try c.encode(y, forKey: .y)
        try c.encode(scaleX, forKey: .scaleX)
        try c.encode(scaleY, forKey: .scaleY)
        try c.encode(minimized, forKey: .minimized)
        try c.encodeIfPresent(chipX, forKey: .chipX)
        try c.encodeIfPresent(chipY, forKey: .chipY)
    }

    /// Minimized in place: the chip takes the panel's spot on the canvas rather than the bar.
    func minimizedInPlace() -> PanelState {
        PanelState(x: x, y: y, scaleX: scaleX, scaleY: scaleY, minimized: true, chipX: x, chipY: y)
    }

    /// Restored where its chip sits, so the panel grows back in place.
    func restored() -> PanelState {
        PanelState(x: chipX.map(clamp01) ?? x, y: chipY.map(clamp01) ?? y, scaleX: scaleX, scaleY: scaleY, minimized: false)
    }

    /// The chip moved to `center` (normalized), or back into the minimized bar for nil.
    func withChip(at center: CGPoint?) -> PanelState {
        PanelState(x: x, y: y, scaleX: scaleX, scaleY: scaleY, minimized: minimized, chipX: center?.x, chipY: center?.y)
    }
}

/// Where the toolbar sits: its top-leading corner, normalized to the canvas, and whether
/// it stands as a column instead of a row.
struct ToolbarState: Codable, Equatable {
    var x: CGFloat
    var y: CGFloat
    var vertical: Bool
}

@MainActor
final class LayoutStore: ObservableObject {
    @Published var panels: [PanelID: PanelState] { didSet { save() } }
    /// Panels taken off the canvas and out of the minimized bar entirely. Their
    /// `PanelState` stays in `panels`, so bringing one back puts it where it was.
    @Published var removed: Set<PanelID> { didSet { saveRemoved() } }
    @Published var toolbar: ToolbarState { didSet { saveToolbar() } }
    @Published var customizing = false

    private let key = "panelLayout.v1"
    private let removedKey = "panelRemoved.v1"
    private let toolbarKey = "toolbar.v1"

    /// Top-left, where the control row used to be.
    static let defaultToolbar = ToolbarState(x: 0, y: 0, vertical: false)

    static let defaults: [PanelID: PanelState] = [
        .pace: PanelState(x: 0.28, y: 0.22),
        .mileage: PanelState(x: 0.72, y: 0.55),
        .incline: PanelState(x: 0.72, y: 0.22),
        .power: PanelState(x: 0.28, y: 0.72),
        .cadence: PanelState(x: 0.72, y: 0.72),
        .heartRate: PanelState(x: 0.5, y: 0.85),
        .workout: PanelState(x: 0.5, y: 0.4),
        .engine: PanelState(x: 0.28, y: 0.47),
        .plan: PanelState(x: 0.5, y: 0.62),
        .erg: PanelState(x: 0.9, y: 0.4),
        .ftp: PanelState(x: 0.9, y: 0.22)
    ]
    
    init() {
        if let data = UserDefaults.standard.data(forKey: key),
           let stored = try? JSONDecoder().decode([String: PanelState].self, from: data) {
            var restored: [PanelID: PanelState] = [:]
            for (raw, value) in stored { if let id = PanelID(rawValue: raw) { restored[id] = value } }
            panels = LayoutStore.defaults.merging(restored) { _, saved in saved }
        } else {
            panels = LayoutStore.defaults
        }
        let storedRemoved = UserDefaults.standard.stringArray(forKey: removedKey) ?? []
        removed = Set(storedRemoved.compactMap(PanelID.init(rawValue:)))
        if let data = UserDefaults.standard.data(forKey: toolbarKey),
           let stored = try? JSONDecoder().decode(ToolbarState.self, from: data) {
            toolbar = stored
        } else {
            toolbar = LayoutStore.defaultToolbar
        }
    }

    /// Back to the default layout, with every removed panel returned and the toolbar home.
    func reset() {
        panels = LayoutStore.defaults
        removed = []
        toolbar = LayoutStore.defaultToolbar
    }

    func remove(_ id: PanelID) { removed.insert(id) }
    func restore(_ id: PanelID) { removed.remove(id) }

    private func saveRemoved() {
        UserDefaults.standard.set(removed.map(\.rawValue).sorted(), forKey: removedKey)
    }

    private func saveToolbar() {
        if let data = try? JSONEncoder().encode(toolbar) { UserDefaults.standard.set(data, forKey: toolbarKey) }
    }

    private func save() {
        let encodable = Dictionary(uniqueKeysWithValues: panels.map { ($0.key.rawValue, $0.value) })
        if let data = try? JSONEncoder().encode(encodable) { UserDefaults.standard.set(data, forKey: key) }
    }
}
