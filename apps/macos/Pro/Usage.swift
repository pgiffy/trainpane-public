import Foundation
import AppKit

/// Usage data, only when the athlete opted in (Help → Share Usage Data, or the first-run
/// sheet). What can be counted is fixed in the core (`core/src/usage.rs`); this records
/// into it, keeps unsent counts on disk across launches, and sends them hourly to
/// `POST /api/usage` with a random install ID that isn't the account's. Thread-safe: the
/// session log reports warnings from its own queue.
final class Usage: @unchecked Sendable {
    static let shared = Usage()

    static let enabledKey = "shareUsageData"
    private static let installIdKey = "usageInstallId"
    private static let lastVersionKey = "usageLastVersion"
    private static let sendEvery: TimeInterval = 3600

    private let log = UsageLog()
    private var pendingFile: URL { AppPaths.config.appendingPathComponent("usage-pending.json") }
    private var sendTimer: Timer?

    var enabled: Bool { UserDefaults.standard.bool(forKey: Self.enabledKey) }

    /// Turning it on makes the install ID; turning it off drops anything unsent.
    @MainActor func setEnabled(_ on: Bool) {
        UserDefaults.standard.set(on, forKey: Self.enabledKey)
        if on {
            if UserDefaults.standard.string(forKey: Self.installIdKey) == nil {
                UserDefaults.standard.set(UUID().uuidString.lowercased(), forKey: Self.installIdKey)
            }
            SessionLog.shared.info("usage", "Usage data on")
        } else {
            log.clear()
            try? FileManager.default.removeItem(at: pendingFile)
            SessionLog.shared.info("usage", "Usage data off")
        }
    }

    private static var version: String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "dev"
    }

    /// At launch: brings back what an earlier launch didn't send, counts the launch and any
    /// update since the last one, and starts the hourly send.
    @MainActor func start() {
        let defaults = UserDefaults.standard
        let previous = defaults.string(forKey: Self.lastVersionKey)
        defaults.set(Self.version, forKey: Self.lastVersionKey)
        guard enabled else { return }
        if let saved = try? String(contentsOf: pendingFile, encoding: .utf8) {
            log.mergeJson(json: saved)
        }
        log.launched()
        if let previous, previous != Self.version { log.updated(from: previous, to: Self.version, ok: true) }
        save()
        sendTimer = Timer.scheduledTimer(withTimeInterval: Self.sendEvery, repeats: true) { _ in
            MainActor.assumeIsolated { Usage.shared.send() }
        }
        // A first send soon after launch, so a short session still reports.
        DispatchQueue.main.asyncAfter(deadline: .now() + 120) { Usage.shared.send() }
    }

    /// At quit: a workout never pushed or trashed counts as unpushed, and what's left is
    /// kept for the next launch.
    func quitting() {
        guard enabled else { return }
        log.workoutOutcome(outcome: .unpushed)
        save()
    }

    // MARK: Recording

    func panelOpen(_ panel: UsagePanel, seconds: Double) {
        guard enabled else { return }
        log.panelOpen(panel: panel, seconds: seconds)
    }

    // What the running workout uses is tracked in the core whether or not usage data is
    // on; only what's recorded is gated.
    func workoutStarted() { log.workoutStarted() }
    func overlay(_ on: Bool) { log.overlay(on: on) }
    func ergWritten() { log.ergWritten() }
    func gearingWritten() { log.gearingWritten() }

    func workoutEnded(mode: WorkoutMode, plan: Bool, stepChime: Bool, seconds: Double) {
        guard enabled else { return }
        log.workoutEnded(mode: mode, plan: plan, stepChime: stepChime, seconds: seconds)
    }

    func workoutOutcome(_ outcome: UsageOutcome) {
        guard enabled else { return }
        log.workoutOutcome(outcome: outcome)
    }

    func pushResult(ok: Bool, code: String, seconds: Double?) {
        guard enabled else { return }
        log.pushResult(ok: ok, code: code, seconds: seconds)
    }

    /// A warning or error in the session log: its target and level only.
    func problem(_ target: String, error: Bool) {
        guard enabled, target != "usage" else { return }
        log.problem(target: target, error: error)
    }

    func landscapeMinute(frames: UInt32, over20: UInt32, over33: UInt32) {
        guard enabled, frames > 0 else { return }
        log.landscapeMinute(frames: frames, over20ms: over20, over33ms: over33)
    }

    func onboarding(furthest: String, finished: Bool) {
        guard enabled else { return }
        log.onboarding(furthest: furthest, finished: finished)
    }

    // MARK: Sending

    private func context() -> UsageContext? {
        guard let id = UserDefaults.standard.string(forKey: Self.installIdKey) else { return nil }
        let v = ProcessInfo.processInfo.operatingSystemVersion
        #if arch(arm64)
        let cpu = "arm64"
        #else
        let cpu = "x86_64"
        #endif
        return UsageContext(installId: id, appVersion: Self.version,
                            os: "macOS \(v.majorVersion).\(v.minorVersion).\(v.patchVersion)", cpu: cpu)
    }

    private func save() {
        guard let context = context(), let json = log.pendingJson(context: context) else {
            try? FileManager.default.removeItem(at: pendingFile)
            return
        }
        try? FileManager.default.createDirectory(at: AppPaths.config, withIntermediateDirectories: true)
        try? json.write(to: pendingFile, atomically: true, encoding: .utf8)
    }

    @MainActor func send() {
        guard enabled, let context = context(), let json = log.pendingJson(context: context),
              let account = AppDelegate.account else { return }
        save()
        Task { @MainActor in
            do {
                try await account.sendUsage(Data(json.utf8))
                self.log.clear()
                self.save()
            } catch {
                // Kept on disk; the next hour tries again.
                SessionLog.shared.info("usage", "Usage data not sent: \(error.localizedDescription)")
            }
        }
    }
}
