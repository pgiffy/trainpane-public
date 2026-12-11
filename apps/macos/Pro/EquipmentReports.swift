import SwiftUI
import AppKit

/// One sent equipment report, as `GET /api/device-reports` lists it.
struct EquipmentReportSummary: Decodable, Identifiable {
    struct Device: Decodable {
        var name: String
        var manufacturer: String?
        var firmware: String?
        var roles: [String]
        var drops: Int
        var worked: Bool?
        var note: String?
    }

    var workoutId: String
    var workoutKind: String
    var workoutSeconds: Int
    var appVersion: String
    var os: String
    var devices: [Device]
    var createdAt: String

    var id: String { workoutId }
}

struct EquipmentReportsEnvelope: Decodable {
    var reports: [EquipmentReportSummary]
}

/// Help → Equipment Reports…: the sharing setting and every report sent from this account.
@MainActor
enum EquipmentReportsWindow {
    private static var window: NSWindow?

    static func show(sensors: SensorStore, account: AccountStore) {
        if let window {
            window.makeKeyAndOrderFront(nil)
            return
        }
        let window = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 560, height: 520),
            styleMask: [.titled, .closable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "Equipment Reports"
        window.isReleasedWhenClosed = false
        window.backgroundColor = NSColor(Theme.void)
        window.contentView = NSHostingView(rootView: EquipmentReportsView(sensors: sensors, account: account))
        window.center()
        window.makeKeyAndOrderFront(nil)
        self.window = window
        NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: window, queue: .main) { _ in
            MainActor.assumeIsolated { Self.window = nil }
        }
    }
}

private struct EquipmentReportsView: View {
    @ObservedObject var sensors: SensorStore
    @ObservedObject var account: AccountStore
    @State private var reports: [EquipmentReportSummary] = []
    @State private var message = "Loading…"

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("EQUIPMENT REPORTS").font(Theme.pixel(11, .black)).kerning(2).foregroundStyle(Theme.cyan)
            Text("When a workout ends, the push popover can send which devices it used, their make, model and firmware, how often they dropped and whether you marked them ✓ or ✕. They build the supported hardware list. No workout data is sent.")
                .font(Theme.pixel(10, .heavy)).foregroundStyle(Theme.inkMuted)
                .fixedSize(horizontal: false, vertical: true)
            Toggle(isOn: $sensors.shareEquipmentReports) {
                Text("Share equipment reports with TrainPane").font(Theme.pixel(10, .heavy)).foregroundStyle(Theme.ink)
            }
            .toggleStyle(.checkbox)
            Divider().overlay(Theme.inkFaint)
            if reports.isEmpty {
                Text(message.uppercased()).font(Theme.pixel(9, .heavy)).kerning(1).foregroundStyle(Theme.inkFaint)
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 10) {
                    ForEach(reports) { report in
                        VStack(alignment: .leading, spacing: 3) {
                            Text("\(String(report.createdAt.prefix(10))) · \(report.workoutKind.uppercased()) · \(report.workoutSeconds / 60) MIN · \(report.appVersion) · \(report.os)")
                                .font(Theme.pixel(9, .black)).kerning(1).foregroundStyle(Theme.inkFaint)
                            ForEach(Array(report.devices.enumerated()), id: \.offset) { _, device in
                                Text(Self.line(device))
                                    .font(Theme.pixel(10, .heavy)).foregroundStyle(Theme.ink)
                                    .fixedSize(horizontal: false, vertical: true)
                            }
                        }
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
        }
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .background(Theme.void)
        .task { await load() }
    }

    private static func line(_ device: EquipmentReportSummary.Device) -> String {
        let verdict = device.worked.map { $0 ? "✓" : "✕" } ?? "–"
        var parts = [device.name, device.manufacturer, device.firmware.map { "fw \($0)" }].compactMap { $0 }.filter { !$0.isEmpty }
        parts.append(device.roles.joined(separator: ", "))
        if device.drops > 0 { parts.append("\(device.drops) drop\(device.drops == 1 ? "" : "s")") }
        if let note = device.note, !note.isEmpty { parts.append("“\(note)”") }
        return "\(verdict) " + parts.joined(separator: " · ")
    }

    private func load() async {
        guard account.state == .signedIn else {
            message = "Sign in to see the reports sent from your account"
            return
        }
        do {
            reports = try await account.equipmentReports()
            message = "None sent yet"
        } catch {
            message = error.localizedDescription
        }
    }
}
