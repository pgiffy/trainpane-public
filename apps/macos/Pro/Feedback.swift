import AppKit

// "Send feedback": a new email to feedback@trainpane.com with this session's log attached
// and the app version, macOS version and connected devices filled in. Nothing is sent
// until the tester presses Send in their own email app, so they can read the log first.

enum Feedback {
    static let address = "feedback@trainpane.com"

    @MainActor static func compose(devices: [String]) {
        let log = SessionLog.shared
        let subject = "TrainPane feedback"
        let body = """
        What happened, or what would you like to see?



        ——
        TrainPane \(appVersion) · macOS \(ProcessInfo.processInfo.operatingSystemVersionString)
        Connected: \(devices.isEmpty ? "nothing" : devices.joined(separator: ", "))
        """

        // A copy, named for the person reading the email, so the live file keeps going.
        let stamp = ISO8601DateFormatter.string(from: Date(), timeZone: .current, formatOptions: [.withFullDate, .withTime])
        let copy = FileManager.default.temporaryDirectory.appendingPathComponent("TrainPane log \(stamp).log")
        do {
            try? FileManager.default.removeItem(at: copy)
            try log.export(to: copy)
        } catch {
            log.error("feedback", "Copying the log failed: \(error.localizedDescription)")
        }
        let hasLog = FileManager.default.fileExists(atPath: copy.path)

        if let mail = NSSharingService(named: .composeEmail) {
            let items: [Any] = hasLog ? [body as NSString, copy] : [body as NSString]
            if mail.canPerform(withItems: items) {
                mail.recipients = [address]
                mail.subject = subject
                mail.perform(withItems: items)
                log.info("feedback", "Opened a feedback email\(hasLog ? " with the log attached" : "")")
                return
            }
        }

        // No email app that takes attachments: leave the log on the Desktop, show it, and
        // open a plain email that asks for it.
        var note = body
        if hasLog {
            let desktop = FileManager.default.homeDirectoryForCurrentUser
                .appendingPathComponent("Desktop").appendingPathComponent(copy.lastPathComponent)
            do {
                try? FileManager.default.removeItem(at: desktop)
                try FileManager.default.copyItem(at: copy, to: desktop)
                NSWorkspace.shared.activateFileViewerSelecting([desktop])
                note += "\n\nPlease attach \"\(desktop.lastPathComponent)\" from your Desktop."
            } catch {
                log.error("feedback", "Saving the log to the Desktop failed: \(error.localizedDescription)")
            }
        }
        var mailto = URLComponents()
        mailto.scheme = "mailto"
        mailto.path = address
        mailto.queryItems = [URLQueryItem(name: "subject", value: subject), URLQueryItem(name: "body", value: note)]
        if let url = mailto.url { NSWorkspace.shared.open(url) }
        log.info("feedback", "Opened a feedback email without an attachment; the log is on the Desktop")
    }

    private static var appVersion: String {
        let info = Bundle.main.infoDictionary
        let version = info?["CFBundleShortVersionString"] as? String ?? "?"
        let build = info?["CFBundleVersion"] as? String ?? "?"
        return "\(version) (\(build))"
    }
}
