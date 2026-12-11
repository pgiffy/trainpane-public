import Foundation

/// One log file per launch in `~/Library/Logs/Trainpane` (Console.app lists that
/// folder too). Each line is written as it happens, so a crash or a hung BLE stack still
/// leaves everything up to that point on disk. The Rust core logs into the same file
/// through `LogSink`, so its decode failures, plan loads and ERG decisions sit in order
/// with the app's connection events.
final class SessionLog: LogSink, @unchecked Sendable {
    static let shared = SessionLog()
    /// Older sessions are pruned at launch beyond this many files.
    private static let keep = 20

    static var directory: URL {
        AppPaths.logs
    }

    let fileURL: URL
    /// Everything below runs on this queue: the handle and the formatter are not
    /// thread-safe, and the core may call in from any thread.
    private let queue = DispatchQueue(label: "trainpane.session-log")
    private var handle: FileHandle?
    private let timestamp: ISO8601DateFormatter = {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return formatter
    }()

    private init() {
        let stamp = DateFormatter()
        stamp.locale = Locale(identifier: "en_US_POSIX")
        stamp.dateFormat = "yyyy-MM-dd_HH-mm-ss"
        fileURL = Self.directory.appendingPathComponent("session-\(stamp.string(from: Date())).log")
    }

    /// Opens this session's file and routes core logging into it. Logging never stops the
    /// app: if the file cannot be created, lines are simply dropped.
    func start() {
        queue.sync {
            let fm = FileManager.default
            try? fm.createDirectory(at: Self.directory, withIntermediateDirectories: true)
            fm.createFile(atPath: fileURL.path, contents: nil)
            handle = try? FileHandle(forWritingTo: fileURL)
            pruneOldSessions()
        }
        let info = Bundle.main.infoDictionary
        let version = info?["CFBundleShortVersionString"] as? String ?? "dev"
        write(.info, "app", "TrainPane \(version) on macOS \(ProcessInfo.processInfo.operatingSystemVersionString)")
        setLogSink(sink: self, maxLevel: .info)
    }

    func info(_ target: String, _ message: String) { write(.info, target, message) }
    func warn(_ target: String, _ message: String) { write(.warn, target, message) }
    func error(_ target: String, _ message: String) { write(.error, target, message) }

    func write(_ level: LogLevel, _ target: String, _ message: String) {
        let now = Date()
        #if PRO
        // Usage data counts warnings and errors by target, never the message.
        if level == .warn || level == .error { Usage.shared.problem(target, error: level == .error) }
        #endif
        queue.async {
            guard let handle = self.handle else { return }
            let line = "\(self.timestamp.string(from: now)) \(Self.label(level)) [\(target)] \(message)\n"
            try? handle.write(contentsOf: Data(line.utf8))
        }
    }

    /// `LogSink`: everything the Rust core logs arrives here.
    func log(level: LogLevel, target: String, message: String) {
        write(level, target, message)
    }

    /// Copies this session's log to `destination`, replacing anything already there (the
    /// save panel has asked about that).
    func export(to destination: URL) throws {
        try queue.sync {
            try handle?.synchronize()
            let fm = FileManager.default
            if fm.fileExists(atPath: destination.path) { try fm.removeItem(at: destination) }
            try fm.copyItem(at: fileURL, to: destination)
        }
    }

    private static func label(_ level: LogLevel) -> String {
        switch level {
        case .error: return "ERROR"
        case .warn: return "WARN "
        case .info: return "INFO "
        case .debug: return "DEBUG"
        case .trace: return "TRACE"
        }
    }

    /// The log of the launch before this one, e.g. the session that just crashed.
    static func previousSession() -> URL? {
        let current = shared.fileURL.lastPathComponent
        return ((try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? [])
            .filter { $0.lastPathComponent.hasPrefix("session-") && $0.pathExtension == "log" && $0.lastPathComponent < current }
            .max { $0.lastPathComponent < $1.lastPathComponent }
    }

    /// Session names sort by time, so the oldest are first.
    private func pruneOldSessions() {
        let fm = FileManager.default
        let sessions = ((try? fm.contentsOfDirectory(at: Self.directory, includingPropertiesForKeys: nil)) ?? [])
            .filter { $0.lastPathComponent.hasPrefix("session-") && $0.pathExtension == "log" }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
        for old in sessions.dropLast(Self.keep) { try? fm.removeItem(at: old) }
    }
}
