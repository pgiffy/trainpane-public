import AppKit

// Updates on the Mac, until Sparkle can install them (it waits on Developer ID signing; see
// docs/roadmap.md). At launch this reads web/downloads/latest.json from trainpane.com, which
// the release workflow writes, and when it names a newer build it asks whether to download
// it. The ask waits until TrainPane is in front with no workout running and nothing else
// on screen, so it never lands over a ride or another app. Help → Check for Updates… asks
// straight away.

@MainActor enum Updates {
    private static let feed = URL(string: "https://trainpane.com/downloads/latest.json")!
    /// The build whose ask was dismissed with "Don't remind me about this version" ticked.
    private static let skippedBuildKey = "updateSkippedBuild"
    /// How often a waiting ask looks again for a moment to show itself.
    private static let retryEvery: UInt64 = 30_000_000_000

    private struct Release: Decodable {
        let version: String
        let build: Int
        let url: URL
        let minimumMacOS: String?
    }

    private static var waiting = false

    private static var currentVersion: String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "?"
    }
    /// The release workflow stamps the run number; a local build keeps Info.plist's 1.
    private static var currentBuild: Int {
        Int(Bundle.main.infoDictionary?["CFBundleVersion"] as? String ?? "") ?? 0
    }

    /// The launch check: quiet unless there is something newer to offer.
    static func checkAtLaunch() {
        guard currentBuild > 1 else { return }
        Task { await check(manual: false) }
    }

    /// Help → Check for Updates…: always answers, and ignores a skipped version.
    static func checkNow() {
        Task { await check(manual: true) }
    }

    private static func check(manual: Bool) async {
        let release: Release
        do {
            release = try await fetch()
        } catch {
            SessionLog.shared.warn("update", "Update check failed: \(error.localizedDescription)")
            if manual {
                tell("Couldn't check for updates", "TrainPane couldn't reach trainpane.com. Check your connection and try again.")
            }
            return
        }
        guard release.build > currentBuild else {
            if manual { tell("TrainPane is up to date", "You have the newest version, \(currentVersion).") }
            return
        }
        if let minimum = release.minimumMacOS, !runs(on: minimum) {
            SessionLog.shared.info("update", "TrainPane \(release.version) needs macOS \(minimum); not offered")
            if manual {
                tell("TrainPane \(release.version) needs a newer macOS", "It runs on macOS \(minimum) or later. Version \(currentVersion) keeps working on this Mac.")
            }
            return
        }
        if !manual && UserDefaults.standard.integer(forKey: skippedBuildKey) == release.build { return }
        SessionLog.shared.info("update", "TrainPane \(release.version) is available (this is \(currentVersion))")

        if manual {
            offer(release)
            return
        }
        // Once per launch, then hold until it won't interrupt anything.
        guard !waiting else { return }
        waiting = true
        while !goodMoment {
            try? await Task.sleep(nanoseconds: retryEvery)
        }
        waiting = false
        offer(release)
    }

    private static func fetch() async throws -> Release {
        var request = URLRequest(url: feed, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 15)
        request.setValue("TrainPane/\(currentVersion) (macOS)", forHTTPHeaderField: "User-Agent")
        let (data, response) = try await URLSession.shared.data(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
            throw URLError(.badServerResponse)
        }
        return try JSONDecoder().decode(Release.self, from: data)
    }

    /// In front, no workout, and no sheet or alert already up (the setup sheet, a crash report).
    private static var goodMoment: Bool {
        NSApp.isActive && !KeepAwake.workoutRunning && NSApp.modalWindow == nil
            && !NSApp.windows.contains { $0.attachedSheet != nil }
    }

    private static func offer(_ release: Release) {
        let alert = NSAlert()
        alert.messageText = "TrainPane \(release.version) is available"
        alert.informativeText = "You have \(currentVersion). Download the new version, open it, and drag TrainPane into Applications to replace this one. Your plans and settings stay as they are."
        alert.addButton(withTitle: "Download")
        alert.addButton(withTitle: "What's New")
        alert.addButton(withTitle: "Later")
        alert.showsSuppressionButton = true
        alert.suppressionButton?.title = "Don't remind me about this version"

        let answer = alert.runModal()
        if alert.suppressionButton?.state == .on {
            UserDefaults.standard.set(release.build, forKey: skippedBuildKey)
        }
        switch answer {
        case .alertFirstButtonReturn:
            SessionLog.shared.info("update", "Downloading TrainPane \(release.version)")
            NSWorkspace.shared.open(release.url)
        case .alertSecondButtonReturn:
            NSWorkspace.shared.open(URL(string: "https://trainpane.com/changes/#v\(release.version)")!)
        default:
            SessionLog.shared.info("update", "TrainPane \(release.version) not downloaded for now")
        }
    }

    private static func tell(_ title: String, _ text: String) {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = text
        alert.runModal()
    }

    /// Whether this Mac's macOS is at least `minimum` ("13.0").
    private static func runs(on minimum: String) -> Bool {
        let parts = minimum.split(separator: ".").compactMap { Int($0) }
        let required = OperatingSystemVersion(
            majorVersion: parts.first ?? 0,
            minorVersion: parts.count > 1 ? parts[1] : 0,
            patchVersion: parts.count > 2 ? parts[2] : 0
        )
        return ProcessInfo.processInfo.isOperatingSystemAtLeast(required)
    }
}
