import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

/// Quit funnels through here so every route — the Quit key, the app menu, ⌘Q, closing the
/// window — stops ERG and drops the BLE link before the process goes away.
final class AppDelegate: NSObject, NSApplicationDelegate {
    @MainActor static weak var store: SensorStore?
    #if PRO
    @MainActor static weak var account: AccountStore?
    #endif
    /// Asks before a workout that was never pushed is lost; false keeps the app open.
    /// Set by `ContentView`, which knows the account and the push popover.
    @MainActor static var confirmQuit: (() -> Bool)?

    func applicationWillTerminate(_ notification: Notification) {
        #if PRO
        Usage.shared.quitting()
        #endif
    }

    func applicationDidBecomeActive(_ notification: Notification) {
        MainActor.assumeIsolated { KeepAwake.inFront = true }
    }

    func applicationDidResignActive(_ notification: Notification) {
        MainActor.assumeIsolated { KeepAwake.inFront = false }
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        MainActor.assumeIsolated {
            if let confirmQuit = AppDelegate.confirmQuit, !confirmQuit() { return .terminateCancel }
            guard let store = AppDelegate.store, store.needsQuitTeardown else { return .terminateNow }
            store.beginQuitTeardown { sender.reply(toApplicationShouldTerminate: true) }
            return .terminateLater
        }
    }
}

/// Stops the display and the Mac from idling to sleep while TrainPane is in front or a
/// workout is running (in overlay mode the app underneath is usually in front). Sleeping
/// by hand — the lid, the power button — still works.
@MainActor enum KeepAwake {
    static var inFront = false { didSet { update() } }
    static var workoutRunning = false { didSet { update() } }
    private static var activity: NSObjectProtocol?

    private static func update() {
        let wanted = inFront || workoutRunning
        if wanted, activity == nil {
            activity = ProcessInfo.processInfo.beginActivity(
                options: [.idleDisplaySleepDisabled, .idleSystemSleepDisabled],
                reason: workoutRunning ? "A TrainPane workout is running" : "TrainPane is in front"
            )
            SessionLog.shared.info("app", "Keeping the display awake")
        } else if !wanted, let current = activity {
            ProcessInfo.processInfo.endActivity(current)
            activity = nil
            SessionLog.shared.info("app", "Display may sleep again")
        }
    }
}

/// Locations on disk that carry the product name, kept in one place.
enum AppPaths {
    private static var home: URL { FileManager.default.homeDirectoryForCurrentUser }

    /// Plans (`workouts/`) and the push config (`push.json`).
    static var config: URL { home.appendingPathComponent(".config/trainpane", isDirectory: true) }
    static var logs: URL { home.appendingPathComponent("Library/Logs/Trainpane", isDirectory: true) }

    /// Where config lived under earlier names (Wattpane, then KICKR Telemetry before it),
    /// newest first.
    private static var legacyConfigs: [URL] {
        [".config/wattpane", ".config/kickr-telemetry"].map { home.appendingPathComponent($0, isDirectory: true) }
    }

    /// Moves the newest pre-rename config directory into place once, so existing plans and
    /// the push token keep working. Never overwrites a config that already exists.
    static func migrateLegacyConfig() {
        let files = FileManager.default
        guard !files.fileExists(atPath: config.path),
              let legacyConfig = legacyConfigs.first(where: { files.fileExists(atPath: $0.path) }) else { return }
        do {
            try files.moveItem(at: legacyConfig, to: config)
            SessionLog.shared.info("app", "Moved \(legacyConfig.path) to \(config.path)")
        } catch {
            SessionLog.shared.warn("app", "Cannot move \(legacyConfig.path): \(error.localizedDescription)")
        }
    }
}

@main struct TrainpaneApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    #if PRO
    @AppStorage(Usage.enabledKey) private var shareUsage = false
    #endif

    init() {
        // First thing, so everything after launch — Bluetooth state included — is logged.
        SessionLog.shared.start()
        AppPaths.migrateLegacyConfig()
    }

    var body: some Scene {
        WindowGroup { ContentView() }
            .commands {
                CommandGroup(replacing: .help) {
                    Button("Setup & Safety…") { Onboarding.reopen() }
                    #if PRO
                    Button("Check for Updates…") { Updates.checkNow() }
                    Button("What's New") {
                        let version = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? ""
                        NSWorkspace.shared.open(URL(string: "https://trainpane.com/changes/#v\(version)")!)
                    }
                    Toggle("Share Usage Data", isOn: Binding(
                        get: { shareUsage },
                        set: { on in MainActor.assumeIsolated { Usage.shared.setEnabled(on) } }
                    ))
                    Button("Equipment Reports…") {
                        if let store = AppDelegate.store, let account = AppDelegate.account {
                            EquipmentReportsWindow.show(sensors: store, account: account)
                        }
                    }
                    Button("Send Feedback…") { Feedback.compose(devices: AppDelegate.store?.connectedDeviceNames ?? []) }
                    Button("Email Support…") {
                        NSWorkspace.shared.open(URL(string: "mailto:support@trainpane.com")!)
                    }
                    #endif
                }
            }
    }
}
