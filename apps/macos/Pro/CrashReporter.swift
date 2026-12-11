import AppKit

// Crash reports: when TrainPane crashes, macOS writes a report to
// ~/Library/Logs/DiagnosticReports. On the next launch this finds any written since the
// last check and asks whether to send the newest, with the crashed session's log, to the
// TrainPane API (backend/src/routes/crashReports.js). Nothing is sent without a yes.

enum CrashReporter {
    private static let checkedKey = "crashReportsCheckedAt"
    /// The API takes up to 2 MB a report; these keep well inside it.
    private static let maxReportBytes = 900_000
    private static let maxLogBytes = 600_000

    private static var reportsDirectory: URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/DiagnosticReports", isDirectory: true)
    }

    /// Looks for crash reports from earlier launches and offers to send the newest.
    @MainActor static func checkAtLaunch(account: AccountStore) {
        let defaults = UserDefaults.standard
        let lastChecked = defaults.object(forKey: checkedKey) as? Date
        defaults.set(Date(), forKey: checkedKey)
        // The first launch with this feature starts the clock; older crashes aren't offered.
        guard let lastChecked, let report = newestReport(since: lastChecked) else { return }
        SessionLog.shared.warn("crash", "Found a crash report from the last session: \(report.lastPathComponent)")

        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = "TrainPane quit unexpectedly last time"
        alert.informativeText = "Send the crash report and that session's log to help fix it? They include your Mac's model and macOS version, the devices you connected and what the app was doing. See trainpane.com/privacy."
        let note = NSTextField(frame: NSRect(x: 0, y: 0, width: 300, height: 24))
        note.placeholderString = "What were you doing? (optional)"
        alert.accessoryView = note
        alert.addButton(withTitle: "Send Report")
        alert.addButton(withTitle: "Don't Send")
        alert.window.initialFirstResponder = note
        guard alert.runModal() == .alertFirstButtonReturn else {
            SessionLog.shared.info("crash", "Crash report not sent")
            return
        }

        let body: Data
        do {
            body = try payload(report: report, note: note.stringValue)
        } catch {
            SessionLog.shared.error("crash", "Reading the crash report failed: \(error.localizedDescription)")
            return
        }
        Task { @MainActor in
            do {
                try await account.sendCrashReport(body)
                SessionLog.shared.info("crash", "Crash report sent")
            } catch {
                SessionLog.shared.error("crash", "Sending the crash report failed: \(error.localizedDescription)")
            }
        }
    }

    /// TrainPane's newest crash report written after `date`, if any.
    private static func newestReport(since date: Date) -> URL? {
        let fm = FileManager.default
        let keys: [URLResourceKey] = [.contentModificationDateKey]
        let files = (try? fm.contentsOfDirectory(at: reportsDirectory, includingPropertiesForKeys: keys)) ?? []
        return files
            .filter { $0.lastPathComponent.lowercased().hasPrefix("trainpane") && ["ips", "crash"].contains($0.pathExtension) }
            .compactMap { url -> (URL, Date)? in
                guard let modified = try? url.resourceValues(forKeys: Set(keys)).contentModificationDate,
                      modified > date else { return nil }
                return (url, modified)
            }
            .max { $0.1 < $1.1 }?
            .0
    }

    private static func payload(report: URL, note: String) throws -> Data {
        let info = Bundle.main.infoDictionary
        var fields: [String: Any] = [
            "app_version": info?["CFBundleShortVersionString"] as? String ?? "?",
            "build": info?["CFBundleVersion"] as? String ?? "?",
            "macos": ProcessInfo.processInfo.operatingSystemVersionString,
            "report_name": report.lastPathComponent,
            "report": tail(of: report, bytes: maxReportBytes) ?? "",
            "note": String(note.prefix(1000)),
        ]
        // The session that crashed: its last lines matter most, so keep the end.
        if let log = SessionLog.previousSession() {
            fields["log"] = tail(of: log, bytes: maxLogBytes) ?? ""
        }
        return try JSONSerialization.data(withJSONObject: fields)
    }

    /// The last `bytes` of a text file, decoded leniently.
    private static func tail(of url: URL, bytes: Int) -> String? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        return String(decoding: data.suffix(bytes), as: UTF8.self)
    }
}
