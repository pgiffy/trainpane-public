import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

/// Optional panels that have nothing to do with a connected sensor — toggled from the
/// "Extras" control rather than living in `PanelID`/`LayoutStore`, which are wired to
/// `SensorSnapshot`. New non-telemetry panels join this enum, not `PanelID`.
enum ExtraPanelID: String, CaseIterable, Codable, Identifiable {
    case whiteboard
    case countdown
    case webPage
    case stopwatch
    case landscape
    case territory

    var id: String { rawValue }

    /// The panels Extras lists. Territory is held back for now: its code stays, but it
    /// can't be opened, and one left open by an older build is closed at launch.
    static let offered = allCases.filter { $0 != .territory }

    var title: String {
        switch self {
        case .whiteboard: return "Whiteboard"
        case .countdown: return "Countdown"
        case .webPage: return "Web Page"
        case .stopwatch: return "Stopwatch"
        case .landscape: return "Landscape"
        case .territory: return "Territory"
        }
    }

    var glyph: String {
        switch self {
        case .whiteboard: return "✎"
        case .countdown: return "⚑"
        case .webPage: return "⊞"
        case .stopwatch: return "◷"
        case .landscape: return "⛰"
        case .territory: return "◩"
        }
    }
}

/// Tracks which optional panels are currently shown. Deliberately separate from
/// `LayoutStore`: these panels have no sensor-driven content and no drag/resize state,
/// just an on/off switch that persists across launches.
@MainActor
final class ExtrasStore: ObservableObject {
    @Published var visible: Set<ExtraPanelID> { didSet { save() } }

    private let key = "extraPanels.v1"

    init() {
        if let data = UserDefaults.standard.data(forKey: key),
           let stored = try? JSONDecoder().decode([String].self, from: data) {
            visible = Set(stored.compactMap(ExtraPanelID.init(rawValue:))).intersection(ExtraPanelID.offered)
        } else {
            visible = []
        }
    }

    func toggle(_ id: ExtraPanelID) {
        if visible.contains(id) { visible.remove(id) } else { visible.insert(id) }
    }

    private func save() {
        let encodable = visible.map(\.rawValue)
        if let data = try? JSONEncoder().encode(encodable) { UserDefaults.standard.set(data, forKey: key) }
    }
}

private struct RaceCountdownRecord: Codable {
    var name: String
    var date: Date
}

/// Race name + target date for the Countdown extra panel. Persisted via
/// `UserDefaults.standard`, the same mechanism `ExtrasStore` uses for panel
/// visibility — keyed off the app's fixed `CFBundleIdentifier` (see `Info.plist`),
/// so it survives both relaunches and rebuilds, not just the current process.
@MainActor
final class RaceCountdownStore: ObservableObject {
    @Published var name: String { didSet { save() } }
    @Published var date: Date? { didSet { save() } }
    /// Box position/size in the panel canvas, persisted so the panel reopens where the
    /// athlete left it — the same normalized geometry the telemetry panels use.
    @Published var geometry: PanelState { didSet { saveGeometry() } }

    private let key = "raceCountdown.v1"
    private let geometryKey = "raceCountdown.geometry.v1"

    init() {
        if let data = UserDefaults.standard.data(forKey: key),
           let record = try? JSONDecoder().decode(RaceCountdownRecord.self, from: data) {
            name = record.name
            date = record.date
        } else {
            name = ""
            date = nil
        }
        if let data = UserDefaults.standard.data(forKey: geometryKey),
           let stored = try? JSONDecoder().decode(PanelState.self, from: data) {
            geometry = stored
        } else {
            geometry = PanelState(x: 0.82, y: 0.32)
        }
    }

    private func saveGeometry() {
        if let data = try? JSONEncoder().encode(geometry) { UserDefaults.standard.set(data, forKey: geometryKey) }
    }

    func set(name: String, date: Date) {
        self.name = name
        self.date = date
    }

    func clear() {
        name = ""
        date = nil
    }

    private func save() {
        guard let date else {
            UserDefaults.standard.removeObject(forKey: key)
            return
        }
        if let data = try? JSONEncoder().encode(RaceCountdownRecord(name: name, date: date)) {
            UserDefaults.standard.set(data, forKey: key)
        }
    }
}

/// Last URL loaded in the Web Page extra panel. Persisted the same way as
/// `RaceCountdownStore` — a plain string is simplest here, no JSON needed.
@MainActor
final class WebPageStore: ObservableObject {
    @Published var urlString: String { didSet { save() } }
    /// Box position/size in the panel canvas, persisted like the URL so the panel reopens
    /// where it was left.
    @Published var geometry: PanelState { didSet { saveGeometry() } }

    private let key = "webPage.v1"
    private let geometryKey = "webPage.geometry.v1"

    init() {
        urlString = UserDefaults.standard.string(forKey: key) ?? ""
        if let data = UserDefaults.standard.data(forKey: geometryKey),
           let stored = try? JSONDecoder().decode(PanelState.self, from: data) {
            geometry = stored
        } else {
            geometry = PanelState(x: 0.5, y: 0.5)
        }
    }

    private func save() {
        UserDefaults.standard.set(urlString, forKey: key)
    }

    private func saveGeometry() {
        if let data = try? JSONEncoder().encode(geometry) { UserDefaults.standard.set(data, forKey: geometryKey) }
    }
}

/// Where the Landscape extra panel sits, persisted like `WebPageStore`'s geometry so the
/// scene reopens where it was left.
@MainActor
final class LandscapeStore: ObservableObject {
    @Published var geometry: PanelState { didSet { save() } }

    private let key = "landscape.geometry.v1"

    init() {
        if let data = UserDefaults.standard.data(forKey: key),
           let stored = try? JSONDecoder().decode(PanelState.self, from: data) {
            geometry = stored
        } else {
            geometry = PanelState(x: 0.5, y: 0.15)
        }
    }

    private func save() {
        if let data = try? JSONEncoder().encode(geometry) { UserDefaults.standard.set(data, forKey: key) }
    }
}

/// Where the Territory extra panel sits, persisted like `LandscapeStore`'s geometry.
@MainActor
final class TerritoryStore: ObservableObject {
    @Published var geometry: PanelState { didSet { save() } }

    private let key = "territory.geometry.v1"

    init() {
        if let data = UserDefaults.standard.data(forKey: key),
           let stored = try? JSONDecoder().decode(PanelState.self, from: data) {
            geometry = stored
        } else {
            geometry = PanelState(x: 0.5, y: 0.5)
        }
    }

    private func save() {
        if let data = try? JSONEncoder().encode(geometry) { UserDefaults.standard.set(data, forKey: key) }
    }
}
