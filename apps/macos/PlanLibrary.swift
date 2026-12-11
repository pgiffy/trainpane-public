import Foundation

/// Plans on disk. Same config directory the push endpoint already uses. Parsing,
/// validation, the cursor and ERG decisions live in the Rust core (`WorkoutPlan`,
/// `PlanErgDriver`); this is only where the files are.
struct PlanLibrary {
    static var directory: URL {
        AppPaths.config.appendingPathComponent("workouts", isDirectory: true)
    }

    /// The FTP a `.zwo` plan's percentages are taken from (`@AppStorage` in the Workout
    /// popover); 0 until set or an FTP test fills it in.
    static let ftpKey = "ftpWatts"

    /// Files only — a plan is validated when it is started, so one bad file never hides
    /// the rest of the library. `zwo` adds Zwift files, which ride but can't be edited.
    static func list(zwo: Bool = false) -> [URL] {
        let found = try? FileManager.default.contentsOfDirectory(
            at: directory,
            includingPropertiesForKeys: nil,
            options: [.skipsHiddenFiles]
        )
        return (found ?? [])
            .filter { (["json"] + (zwo ? ["zwo"] : [])).contains($0.pathExtension.lowercased()) }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
    }

    static func isZwo(_ url: URL) -> Bool { url.pathExtension.lowercased() == "zwo" }

    static func load(_ url: URL) throws -> WorkoutPlan {
        guard let data = try? Data(contentsOf: url), let json = String(data: data, encoding: .utf8) else {
            SessionLog.shared.warn("plan", "Cannot read \(url.path)")
            throw PlanError.Invalid(message: "Cannot read \(url.lastPathComponent)")
        }
        // An unnamed plan is labelled by its file, which is what the popover lists.
        let name = url.deletingPathExtension().lastPathComponent
        if isZwo(url) {
            let ftp = UserDefaults.standard.integer(forKey: ftpKey)
            return try WorkoutPlan.fromZwo(xml: json, fallbackName: name, ftpWatts: ftp > 0 ? Double(ftp) : nil)
        }
        return try WorkoutPlan.fromJson(json: json, fallbackName: name)
    }
}
