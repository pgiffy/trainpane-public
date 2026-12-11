import SwiftUI
import AppKit
import UniformTypeIdentifiers

// MARK: - Workout creator

/// A plan being edited. Fields stay as the athlete typed them, so a half-typed value never
/// gets reformatted under the cursor; `json()` turns them into the plan format
/// (`docs/workout-plans.md`) and the core validates the result.
struct DraftPlan: Equatable {
    var name = "New workout"
    var sport = PlanSport.bike
    /// `"hideClock"`: the workout runs without its time and distance left showing.
    var hideClock = false
    var entries = DraftPlan.starting(.bike)

    /// The steps a new plan starts with. A run starts straight into its main effort, with
    /// no warmup.
    static func starting(_ sport: PlanSport) -> [DraftEntry] {
        switch sport {
        case .bike:
            return [
                DraftEntry(steps: [DraftStep(name: "Warmup", duration: "10:00", watts: "120", toWatts: "180", ramp: true)]),
                DraftEntry(steps: [DraftStep(name: "Main", duration: "20:00", watts: "200")]),
                DraftEntry(steps: [DraftStep(name: "Cooldown", duration: "5:00", watts: "110")]),
            ]
        case .run:
            return [
                DraftEntry(steps: [DraftStep(name: "Main", duration: "25:00", pace: "9:30")]),
                DraftEntry(steps: [DraftStep(name: "Cooldown", duration: "5:00", pace: "11:30")]),
            ]
        }
    }

    /// Switches sport. Steps still as a new plan starts them become the other sport's
    /// starting steps; edited steps stay, and a ramp with no end in the new sport's unit
    /// gets its start as its end, so the plan stays valid and the chart keeps showing it.
    mutating func switchSport(to next: PlanSport) {
        guard next != sport else { return }
        if Self.sameSteps(entries, Self.starting(sport)) {
            entries = Self.starting(next)
        } else {
            for e in entries.indices {
                for s in entries[e].steps.indices where entries[e].steps[s].ramp {
                    var step = entries[e].steps[s]
                    if next == .run, step.toPace.trimmingCharacters(in: .whitespaces).isEmpty { step.toPace = step.pace }
                    if next == .bike, step.toWatts.trimmingCharacters(in: .whitespaces).isEmpty { step.toWatts = step.watts }
                    entries[e].steps[s] = step
                }
                // A ride is always timed, so a run step in miles becomes its time at its pace.
                for s in entries[e].steps.indices where next == .bike && entries[e].steps[s].miles {
                    entries[e].steps[s].toggleMiles()
                }
            }
        }
        sport = next
    }

    /// The same steps, whatever their identities.
    private static func sameSteps(_ a: [DraftEntry], _ b: [DraftEntry]) -> Bool {
        let content = { (entries: [DraftEntry]) in
            entries.map { entry in
                [entry.isBlock ? entry.repeatCount : "-"] + entry.steps.flatMap {
                    [$0.name, $0.duration, $0.watts, $0.toWatts, $0.pace, $0.toPace, "\($0.ramp)", "\($0.erg)", "\($0.miles)"]
                }
            }
        }
        return content(a) == content(b)
    }
}

/// A plain step, or a repeat block of steps. One level of nesting only, as in the format.
struct DraftEntry: Identifiable, Equatable {
    let id = UUID()
    var isBlock = false
    var repeatCount = "3"
    var steps: [DraftStep]
}

/// Both a bike target and a run target are kept, so switching sport back and forth loses
/// nothing.
struct DraftStep: Identifiable, Equatable {
    let id = UUID()
    var name = ""
    var duration = "5:00"
    var watts = "150"
    var toWatts = ""
    var pace = "9:30"
    var toPace = ""
    var ramp = false
    var erg = true
    /// A run step measured by distance: `duration` then holds miles (`1.5`).
    var miles = false

    /// Flips a run step between a time and a distance, converting its length at its pace so
    /// the step stays about as long. A length or pace that doesn't read is left as typed.
    mutating func toggleMiles() {
        let typed = duration.trimmingCharacters(in: .whitespaces)
        if let secondsPerMile = parseDuration(pace), secondsPerMile > 0 {
            if miles, let distance = parseMiles(typed) ?? Double(typed) {
                duration = formatDuration(Int((distance * Double(secondsPerMile)).rounded()))
            } else if !miles, let seconds = parseDuration(typed) {
                duration = formatMiles((Double(seconds) / Double(secondsPerMile) * 100).rounded() / 100)
            }
        }
        miles.toggle()
    }
}

extension DraftPlan {
    /// The plan file, or the first problem the core would not get a useful message for.
    func json() -> Result<String, PlanError> {
        var lines = ["{", "  \"version\": 1,", "  \"name\": \(quoted(name.trimmingCharacters(in: .whitespaces))),",
                     "  \"sport\": \"\(sport == .bike ? "bike" : "run")\","]
        if hideClock { lines.append("  \"hideClock\": true,") }
        lines.append("  \"steps\": [")
        var ordinal = 0
        for (index, entry) in entries.enumerated() {
            let comma = index == entries.count - 1 ? "" : ","
            if entry.isBlock {
                guard let count = Int(entry.repeatCount.trimmingCharacters(in: .whitespaces)), count > 0 else {
                    return .failure(.Invalid(message: "Step \(ordinal + 1): repeat count must be a whole number above 0"))
                }
                lines.append("    { \"repeat\": \(count), \"steps\": [")
                for (inner, step) in entry.steps.enumerated() {
                    ordinal += 1
                    switch stepJSON(step, ordinal: ordinal) {
                    case .success(let text): lines.append("      \(text)\(inner == entry.steps.count - 1 ? "" : ",")")
                    case .failure(let error): return .failure(error)
                    }
                }
                lines.append("    ]}\(comma)")
            } else if let step = entry.steps.first {
                ordinal += 1
                switch stepJSON(step, ordinal: ordinal) {
                case .success(let text): lines.append("    \(text)\(comma)")
                case .failure(let error): return .failure(error)
                }
            }
        }
        lines += ["  ]", "}", ""]
        return .success(lines.joined(separator: "\n"))
    }

    private func stepJSON(_ step: DraftStep, ordinal: Int) -> Result<String, PlanError> {
        // A run step is as long as a time or a distance; a ride is always timed. "1.5 mi"
        // and "400 m" read as distances whichever way the step is set.
        let typed = step.duration.trimmingCharacters(in: .whitespaces)
        let length: String
        if let until = parseUntilMiles(typed) {
            guard sport == .run else {
                return .failure(.Invalid(message: "Step \(ordinal): a bike step's length is a time, like 5:00"))
            }
            length = "\"untilMiles\": \(formatMiles(until))"
        } else if let meters = parseMeters(typed) {
            guard sport == .run else {
                return .failure(.Invalid(message: "Step \(ordinal): a bike step's length is a time, like 5:00"))
            }
            length = "\"meters\": \(formatMeters(meters))"
        } else if let miles = parseMiles(typed) ?? (step.miles ? Double(typed) : nil) {
            guard sport == .run else {
                return .failure(.Invalid(message: "Step \(ordinal): a bike step's length is a time, like 5:00"))
            }
            length = "\"miles\": \(formatMiles(miles))"
        } else if !step.miles, let seconds = parseDuration(typed) {
            length = "\"seconds\": \(seconds)"
        } else if step.miles {
            return .failure(.Invalid(message: "Step \(ordinal): \"\(step.duration)\" is not a distance like 1.5 or 0.25"))
        } else {
            let examples = sport == .run ? "5:00, 1:30:00, 1.5 mi, 400 m or to 9 mi" : "5:00 or 1:30:00"
            return .failure(.Invalid(message: "Step \(ordinal): \"\(step.duration)\" is not a length like \(examples)"))
        }
        var fields: [String] = []
        let name = step.name.trimmingCharacters(in: .whitespaces)
        if !name.isEmpty { fields.append("\"name\": \(quoted(name))") }
        fields.append(length)
        switch sport {
        case .bike:
            guard let watts = Int(step.watts.trimmingCharacters(in: .whitespaces)) else {
                return .failure(.Invalid(message: "Step \(ordinal): \"\(step.watts)\" is not a number of watts"))
            }
            fields.append("\"watts\": \(watts)")
            if step.ramp {
                guard let to = Int(step.toWatts.trimmingCharacters(in: .whitespaces)) else {
                    return .failure(.Invalid(message: "Step \(ordinal): the ramp needs an end in watts"))
                }
                fields.append("\"toWatts\": \(to)")
            }
            // Bike plans hold ERG unless told otherwise, so only a free-ride step says so.
            if !step.erg { fields.append("\"erg\": false") }
        case .run:
            fields.append("\"pace\": \(quoted(step.pace.trimmingCharacters(in: .whitespaces)))")
            if step.ramp { fields.append("\"toPace\": \(quoted(step.toPace.trimmingCharacters(in: .whitespaces)))") }
        }
        return .success("{ " + fields.joined(separator: ", ") + " }")
    }

    private func quoted(_ text: String) -> String {
        let data = (try? JSONSerialization.data(withJSONObject: text, options: .fragmentsAllowed)) ?? Data("\"\"".utf8)
        return String(decoding: data, as: UTF8.self)
    }

    /// Reads a plan file back into the editor. The core has already accepted it, so this
    /// only has to map the fields.
    static func from(json: String) -> DraftPlan? {
        struct RawStep: Decodable {
            var name: String?
            var seconds: Double?
            var miles: Double?
            var meters: Double?
            var untilMiles: Double?
            var watts: Double?
            var toWatts: Double?
            var pace: String?
            var toPace: String?
            var erg: Bool?
            var `repeat`: Int?
            var steps: [RawStep]?
        }
        struct RawPlan: Decodable {
            var name: String?
            var sport: String?
            var erg: Bool?
            var hideClock: Bool?
            var steps: [RawStep]
        }
        guard let raw = try? JSONDecoder().decode(RawPlan.self, from: Data(json.utf8)) else { return nil }
        let ergDefault = raw.erg ?? true
        func step(_ s: RawStep) -> DraftStep {
            // Metres stay metres, written out with their unit like "1.5 mi" in a timed step.
            let length = s.untilMiles.map { "to \(formatMiles($0)) mi" } ?? s.meters.map { "\(formatMeters($0)) m" }
                ?? s.miles.map(formatMiles) ?? formatDuration(Int(s.seconds ?? 0))
            var step = DraftStep(name: s.name ?? "", duration: length)
            step.miles = s.miles != nil
            if let watts = s.watts { step.watts = String(Int(watts)) }
            if let pace = s.pace { step.pace = pace }
            if let to = s.toWatts { step.toWatts = String(Int(to)); step.ramp = true }
            if let to = s.toPace { step.toPace = to; step.ramp = true }
            step.erg = s.erg ?? ergDefault
            return step
        }
        var plan = DraftPlan()
        plan.name = raw.name ?? ""
        plan.sport = raw.sport == "run" ? .run : .bike
        plan.hideClock = raw.hideClock ?? false
        plan.entries = raw.steps.map { entry in
            if let count = entry.repeat {
                return DraftEntry(isBlock: true, repeatCount: String(count), steps: (entry.steps ?? []).map(step))
            }
            return DraftEntry(steps: [step(entry)])
        }
        return plan
    }
}

/// `"45"` is minutes; `"m:ss"` and `"h:mm:ss"` read as a clock.
func parseDuration(_ text: String) -> Int? {
    let parts = text.trimmingCharacters(in: .whitespaces).split(separator: ":", omittingEmptySubsequences: false)
    let numbers = parts.compactMap { Int($0) }
    guard numbers.count == parts.count, numbers.allSatisfy({ $0 >= 0 }) else { return nil }
    switch numbers.count {
    case 1: return numbers[0] * 60
    case 2 where numbers[1] < 60: return numbers[0] * 60 + numbers[1]
    case 3 where numbers[1] < 60 && numbers[2] < 60: return numbers[0] * 3600 + numbers[1] * 60 + numbers[2]
    default: return nil
    }
}

func formatDuration(_ seconds: Int) -> String {
    let h = seconds / 3600, m = (seconds % 3600) / 60, s = seconds % 60
    return h > 0 ? String(format: "%d:%02d:%02d", h, m, s) : String(format: "%d:%02d", m, s)
}

let metersPerMile = 1_609.344

/// A distance: `"1.5 mi"`, `".25mi"` or `"2 miles"`. In a step set to time a bare number is
/// minutes, so a distance typed there says so.
func parseMiles(_ text: String) -> Double? {
    var number = text.trimmingCharacters(in: .whitespaces).lowercased()
    guard let unit = ["miles", "mile", "mi"].first(where: number.hasSuffix) else { return nil }
    number = String(number.dropLast(unit.count)).trimmingCharacters(in: .whitespaces)
    guard let miles = Double(number), miles.isFinite else { return nil }
    return miles
}

/// A step run until the workout reaches a distance: `"to 9 mi"` or `"to 9"`.
func parseUntilMiles(_ text: String) -> Double? {
    let lowered = text.trimmingCharacters(in: .whitespaces).lowercased()
    guard lowered.hasPrefix("to ") else { return nil }
    let rest = String(lowered.dropFirst(3)).trimmingCharacters(in: .whitespaces)
    return parseMiles(rest) ?? Double(rest).flatMap { $0.isFinite ? $0 : nil }
}

/// Up to three decimals, without trailing zeros: `1`, `0.5`, `0.125`.
func formatMiles(_ miles: Double) -> String {
    var text = String(format: "%.3f", miles)
    while text.hasSuffix("0") { text.removeLast() }
    if text.hasSuffix(".") { text.removeLast() }
    return text
}

/// A distance in metres, for track reps: `"400 m"`, `"800m"` or `"1000 meters"`.
func parseMeters(_ text: String) -> Double? {
    var number = text.trimmingCharacters(in: .whitespaces).lowercased()
    guard let unit = ["meters", "metres", "meter", "metre", "m"].first(where: number.hasSuffix) else { return nil }
    number = String(number.dropLast(unit.count)).trimmingCharacters(in: .whitespaces)
    guard let meters = Double(number), meters.isFinite else { return nil }
    return meters
}

/// Whole metres, or one decimal when there is one: `400`, `402.3`.
func formatMeters(_ meters: Double) -> String {
    meters == meters.rounded() ? String(Int(meters)) : String(format: "%.1f", meters)
}

/// The creator is its own window, most of the screen, rather than a movable panel: it is
/// for sitting down and writing a plan, not for glancing at mid-workout.
@MainActor
enum WorkoutCreatorWindow {
    private static var window: NSWindow?
    /// Hands a plan to the open creator, so editing from the Workout popover reuses it.
    private static let requests = CreatorRequests()

    /// With `editing`, the creator opens that library file.
    static func show(sensors: SensorStore, editing: URL? = nil) {
        if let editing { requests.open = editing }
        if let window {
            window.makeKeyAndOrderFront(nil)
            return
        }
        let screen = (NSApp.keyWindow?.screen ?? NSScreen.main)?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1280, height: 800)
        let frame = screen.insetBy(dx: screen.width * 0.06, dy: screen.height * 0.06)
        let window = NSWindow(
            contentRect: frame,
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "Workout Creator"
        window.isReleasedWhenClosed = false
        window.minSize = NSSize(width: 820, height: 560)
        window.backgroundColor = NSColor(Theme.void)
        window.contentView = NSHostingView(rootView: WorkoutCreatorView(sensors: sensors, requests: requests) { [weak window] in window?.close() })
        window.setFrame(frame, display: true)
        window.makeKeyAndOrderFront(nil)
        self.window = window
        NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: window, queue: .main) { _ in
            MainActor.assumeIsolated { Self.window = nil }
        }
        SessionLog.shared.info("creator", "Opened the workout creator")
    }
}

/// A library file waiting to be opened in the creator.
@MainActor
final class CreatorRequests: ObservableObject {
    @Published var open: URL?
}

struct WorkoutCreatorView: View {
    @ObservedObject var sensors: SensorStore
    @ObservedObject var requests: CreatorRequests
    let onClose: () -> Void

    @State private var draft = DraftPlan()
    /// The library file being edited, so saving it again does not ask to overwrite.
    @State private var fileURL: URL?
    @State private var status = ""
    @State private var library = PlanLibrary.list()

    private static let error = Color(hex: 0xFF4B4B)

    /// The file and the core's verdict on it, recomputed on every edit.
    private var validation: Result<(json: String, plan: WorkoutPlan), PlanError> {
        draft.json().flatMap { json in
            Result { try WorkoutPlan.fromJson(json: json, fallbackName: nil) }
                .mapError { $0 as? PlanError ?? .Invalid(message: $0.localizedDescription) }
                .map { (json, $0) }
        }
    }

    var body: some View {
        let checked = validation
        HStack(alignment: .top, spacing: 20) {
            libraryList
            VStack(alignment: .leading, spacing: 14) {
                header(checked)
                PlanProfile(steps: (try? checked.get().plan.steps()) ?? [], sport: draft.sport)
                    .frame(height: 190)
                    .pixelBox(fill: Theme.panelDark, border: Theme.ink.opacity(0.3), bevel: false)
                stepList
                footer(checked)
            }
        }
        .padding(20)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .background(Theme.void)
        .onReceive(requests.$open) { url in
            guard let url else { return }
            requests.open = nil
            load(url)
        }
    }

    // MARK: Library

    /// Every plan in the library: pick one to edit it, ✕ to delete it.
    private var libraryList: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("LIBRARY").font(Theme.pixel(9, .black)).kerning(2).foregroundStyle(Theme.inkFaint)
            ScrollView {
                VStack(alignment: .leading, spacing: 4) {
                    if library.isEmpty {
                        Text("NO SAVED PLANS YET")
                            .font(Theme.pixel(9, .heavy)).kerning(1).foregroundStyle(Theme.inkFaint)
                    }
                    ForEach(library, id: \.self) { url in
                        libraryRow(url)
                    }
                }
            }
        }
        .frame(width: 220, alignment: .topLeading)
        .frame(maxHeight: .infinity, alignment: .top)
    }

    private func libraryRow(_ url: URL) -> some View {
        let current = url.standardizedFileURL == fileURL?.standardizedFileURL
        return HStack(spacing: 4) {
            Button { load(url) } label: {
                Text(url.deletingPathExtension().lastPathComponent)
                    .font(Theme.pixel(11, .heavy))
                    .foregroundStyle(current ? Theme.panelDark : Theme.ink)
                    .lineLimit(1).truncationMode(.tail)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, 7).padding(.vertical, 5)
                    .background(current ? Theme.amber.opacity(0.9) : Theme.panel)
                    .overlay(Rectangle().stroke(Theme.ink.opacity(0.3), lineWidth: 1))
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("Edit \(url.lastPathComponent)")
            smallKey("✕") { delete(url) }
                .help("Delete \(url.lastPathComponent)")
        }
    }

    // MARK: Header

    private func header(_ checked: Result<(json: String, plan: WorkoutPlan), PlanError>) -> some View {
        HStack(spacing: 12) {
            CreatorField(placeholder: "Workout name", text: $draft.name, size: 16)
                .frame(maxWidth: 380)
            HStack(spacing: 6) {
                sportKey("Bike", .bike, glyph: "◍")
                sportKey("Run", .run, glyph: "▷")
            }
            // Lit when on, like the sport keys: the workout keeps its clock out of sight.
            ChromeButton(title: "Hide clock", glyph: "◌", tint: draft.hideClock ? Theme.cyan : nil) { draft.hideClock.toggle() }
                .help("Hide the time and distance left while the workout runs; hold SHOW on the Plan pane to peek")
            if let plan = try? checked.get().plan {
                // Steps measured by distance count at their own pace, so the total is an estimate.
                let estimate = plan.steps().contains { $0.distanceMeters != nil } ? "≈ " : ""
                Text("\(estimate)\(formatDuration(Int(plan.totalDuration())))  ·  \(plan.steps().count) STEPS")
                    .font(Theme.pixel(12, .black)).kerning(1.2)
                    .foregroundStyle(Theme.amber)
            }
            Spacer()
            ChromeButton(title: "New", glyph: "＋") {
                draft = DraftPlan()
                fileURL = nil
                status = ""
            }
            if let fileURL {
                ChromeButton(title: "Delete", glyph: "✕") { delete(fileURL) }
            }
            ChromeButton(title: "Open…", glyph: "▸") { open() }
            ChromeButton(title: "Guide", glyph: "↗") { NSWorkspace.shared.open(URL(string: "https://trainpane.com/workouts/")!) }
        }
    }

    private func sportKey(_ title: String, _ sport: PlanSport, glyph: String) -> some View {
        ChromeButton(title: title, glyph: glyph, tint: draft.sport == sport ? Theme.cyan : nil) { draft.switchSport(to: sport) }
    }

    // MARK: Steps

    private var stepList: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 0) {
                columnTitle("#", width: 34)
                columnTitle("Name", width: 200)
                columnTitle(draft.sport == .bike ? "Length" : "Time or miles", width: draft.sport == .bike ? 90 : 140)
                columnTitle(draft.sport == .bike ? "Watts" : "Pace /mi", width: 90)
                columnTitle("Ramp to", width: 150)
                if draft.sport == .bike { columnTitle("ERG", width: 70) }
                Spacer()
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 6) {
                    // Rows find their step by id, not by position: opening another plan
                    // replaces every entry at once, and a row SwiftUI hasn't dropped yet
                    // must not read past the end of the new array.
                    ForEach(draft.entries) { entry in
                        if entry.isBlock {
                            blockView(entry)
                        } else if let step = entry.steps.first {
                            stepRow(binding(step, in: entry.id), label: "\(ordinal(of: step.id))") {
                                entryControls(entry.id)
                            }
                        }
                    }
                    HStack(spacing: 8) {
                        ChromeButton(title: "Step", glyph: "＋", tint: Theme.lime) {
                            draft.entries.append(DraftEntry(steps: [newStep()]))
                        }
                        ChromeButton(title: "Repeat block", glyph: "↻", tint: Theme.violet) {
                            draft.entries.append(DraftEntry(isBlock: true, steps: [
                                newStep(name: "Work", duration: "3:00", hard: true),
                                newStep(name: "Recover", duration: "2:00"),
                            ]))
                        }
                    }
                    .padding(.top, 6)
                }
                .padding(.bottom, 8)
            }
        }
        .frame(maxHeight: .infinity, alignment: .top)
    }

    private func columnTitle(_ title: String, width: CGFloat) -> some View {
        Text(title.uppercased())
            .font(Theme.pixel(9, .black)).kerning(1.6)
            .foregroundStyle(Theme.inkFaint)
            .frame(width: width, alignment: .leading)
    }

    private func blockView(_ entry: DraftEntry) -> some View {
        let id = entry.id
        let repeatCount = Binding(
            get: { draft.entries.first { $0.id == id }?.repeatCount ?? entry.repeatCount },
            set: { count in updateEntry(id) { $0.repeatCount = count } }
        )
        return VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Text("↻ REPEAT").font(Theme.pixel(11, .black)).kerning(1.4).foregroundStyle(Theme.violet)
                CreatorField(placeholder: "3", text: repeatCount).frame(width: 50)
                Text("×").font(Theme.pixel(12, .black)).foregroundStyle(Theme.violet)
                Spacer()
                ChromeButton(title: "Step", glyph: "＋") { updateEntry(id) { $0.steps.append(newStep()) } }
                entryControls(id)
            }
            ForEach(entry.steps) { step in
                stepRow(binding(step, in: id), label: "\(ordinal(of: step.id))") {
                    smallKey("✕") {
                        updateEntry(id) { $0.steps.removeAll { $0.id == step.id } }
                        if draft.entries.first(where: { $0.id == id })?.steps.isEmpty == true {
                            draft.entries.removeAll { $0.id == id }
                        }
                    }
                }
            }
        }
        .padding(10)
        .overlay(Rectangle().stroke(Theme.violet.opacity(0.6), style: StrokeStyle(lineWidth: 1.5, dash: [5, 4])))
    }

    private func stepRow<Controls: View>(_ step: Binding<DraftStep>, label: String, @ViewBuilder controls: () -> Controls) -> some View {
        let bike = draft.sport == .bike
        return HStack(spacing: 0) {
            Text(label).font(Theme.pixel(11, .black)).foregroundStyle(Theme.inkMuted).frame(width: 34, alignment: .leading)
            CreatorField(placeholder: "Name", text: step.name).frame(width: 188).padding(.trailing, 12)
            if bike {
                CreatorField(placeholder: "m:ss", text: step.duration).frame(width: 78).padding(.trailing, 12)
            } else {
                // A run step is timed or measured in miles; the key flips it, converting the length.
                HStack(spacing: 6) {
                    CreatorField(placeholder: step.wrappedValue.miles ? "mi" : "m:ss", text: step.duration).frame(width: 78)
                    smallKey(step.wrappedValue.miles ? "MI" : "TIME", lit: step.wrappedValue.miles) { step.wrappedValue.toggleMiles() }
                }
                .frame(width: 140, alignment: .leading)
            }
            CreatorField(placeholder: bike ? "W" : "m:ss", text: bike ? step.watts : step.pace)
                .frame(width: 78).padding(.trailing, 12)
            HStack(spacing: 6) {
                smallKey(step.wrappedValue.ramp ? "→" : "—", lit: step.wrappedValue.ramp) {
                    step.wrappedValue.ramp.toggle()
                    if step.wrappedValue.ramp {
                        if step.wrappedValue.toWatts.isEmpty { step.wrappedValue.toWatts = step.wrappedValue.watts }
                        if step.wrappedValue.toPace.isEmpty { step.wrappedValue.toPace = step.wrappedValue.pace }
                    }
                }
                if step.wrappedValue.ramp {
                    CreatorField(placeholder: bike ? "W" : "m:ss", text: bike ? step.toWatts : step.toPace).frame(width: 78)
                }
            }
            .frame(width: 150, alignment: .leading)
            if bike {
                smallKey(step.wrappedValue.erg ? "ON" : "OFF", lit: step.wrappedValue.erg) { step.wrappedValue.erg.toggle() }
                    .frame(width: 70, alignment: .leading)
            }
            Spacer(minLength: 8)
            controls()
        }
    }

    /// Move, duplicate and delete for a top-level step or block.
    private func entryControls(_ id: UUID) -> some View {
        HStack(spacing: 4) {
            smallKey("↑") { move(id, by: -1) }
            smallKey("↓") { move(id, by: 1) }
            smallKey("⧉") { duplicate(id) }
            smallKey("✕") { draft.entries.removeAll { $0.id == id } }
        }
    }

    /// A step's fields, found by id on every read and write. Once the step is gone (another
    /// plan opened, the step deleted) reads return its last value and writes do nothing.
    private func binding(_ step: DraftStep, in entryID: UUID) -> Binding<DraftStep> {
        Binding(
            get: { draft.entries.first { $0.id == entryID }?.steps.first { $0.id == step.id } ?? step },
            set: { edited in
                updateEntry(entryID) { entry in
                    guard let index = entry.steps.firstIndex(where: { $0.id == step.id }) else { return }
                    entry.steps[index] = edited
                }
            }
        )
    }

    private func updateEntry(_ id: UUID, _ change: (inout DraftEntry) -> Void) {
        guard let index = draft.entries.firstIndex(where: { $0.id == id }) else { return }
        change(&draft.entries[index])
    }

    private func smallKey(_ title: String, lit: Bool = false, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title)
                .font(Theme.pixel(10, .black))
                .foregroundStyle(lit ? Theme.panelDark : Theme.inkMuted)
                .frame(minWidth: 24)
                .padding(.horizontal, 5).padding(.vertical, 4)
                .background(lit ? Theme.lime.opacity(0.85) : Theme.panel)
                .overlay(Rectangle().stroke(Theme.ink.opacity(0.3), lineWidth: 1))
        }
        .buttonStyle(.plain)
    }

    private func newStep(name: String = "", duration: String = "5:00", hard: Bool = false) -> DraftStep {
        DraftStep(name: name, duration: duration, watts: hard ? "260" : "150", pace: hard ? "7:30" : "9:30")
    }

    /// Step numbers as the flattened plan counts them before repeats: what error messages
    /// refer to.
    private func ordinal(of id: UUID) -> Int {
        let all = draft.entries.flatMap(\.steps)
        return (all.firstIndex { $0.id == id } ?? 0) + 1
    }

    private func move(_ id: UUID, by offset: Int) {
        guard let index = draft.entries.firstIndex(where: { $0.id == id }) else { return }
        let target = index + offset
        guard draft.entries.indices.contains(target) else { return }
        draft.entries.swapAt(index, target)
    }

    /// Copies get fresh identities, so the two rows edit independently.
    private func duplicate(_ id: UUID) {
        guard let index = draft.entries.firstIndex(where: { $0.id == id }) else { return }
        let original = draft.entries[index]
        var copy = DraftEntry(isBlock: original.isBlock, repeatCount: original.repeatCount, steps: [])
        copy.steps = original.steps.map { step in
            var fresh = DraftStep()
            fresh.name = step.name; fresh.duration = step.duration
            fresh.watts = step.watts; fresh.toWatts = step.toWatts
            fresh.pace = step.pace; fresh.toPace = step.toPace
            fresh.ramp = step.ramp; fresh.erg = step.erg
            return fresh
        }
        draft.entries.insert(copy, at: index + 1)
    }

    // MARK: Footer

    private func footer(_ checked: Result<(json: String, plan: WorkoutPlan), PlanError>) -> some View {
        HStack(spacing: 10) {
            switch checked {
            case .success:
                Text(status.isEmpty ? "✓ READY" : status.uppercased())
                    .font(Theme.pixel(11, .black)).kerning(1.2).foregroundStyle(Theme.lime)
            case .failure(.Invalid(let message)):
                Text("✕ " + message.uppercased())
                    .font(Theme.pixel(11, .black)).kerning(1.2).foregroundStyle(Self.error)
                    .lineLimit(2)
            }
            Spacer()
            ChromeButton(title: "Close", glyph: "✕") { onClose() }
            if case .success(let result) = checked {
                ChromeButton(title: "Save", glyph: "✓", tint: Theme.lime, shortcut: KeyboardShortcut("s", modifiers: .command)) {
                    save(result.json)
                }
                if !sensors.snapshot.workoutActive {
                    ChromeButton(title: "Save & start", glyph: "▷", tint: Theme.amber) {
                        guard save(result.json) else { return }
                        sensors.startWorkout(plan: result.plan)
                        onClose()
                    }
                }
            }
        }
    }

    // MARK: Files

    /// Into the plan library, named after the workout. Asks before replacing a different
    /// file of the same name.
    @discardableResult
    private func save(_ json: String) -> Bool {
        let base = draft.name.trimmingCharacters(in: .whitespaces)
            .components(separatedBy: CharacterSet(charactersIn: "/:\\")).joined(separator: "-")
        let url = PlanLibrary.directory.appendingPathComponent((base.isEmpty ? "Workout" : base) + ".json")
        if url != fileURL, FileManager.default.fileExists(atPath: url.path) {
            let alert = NSAlert()
            alert.messageText = "Replace \(url.lastPathComponent)?"
            alert.informativeText = "A plan with this name is already in your library."
            alert.addButton(withTitle: "Replace")
            alert.addButton(withTitle: "Cancel")
            guard alert.runModal() == .alertFirstButtonReturn else { return false }
        }
        do {
            try FileManager.default.createDirectory(at: PlanLibrary.directory, withIntermediateDirectories: true)
            try json.write(to: url, atomically: true, encoding: .utf8)
            // A renamed plan moves: the file under its old name goes, rather than staying
            // behind as a second copy.
            if let previous = fileURL, previous.standardizedFileURL != url.standardizedFileURL,
               FileManager.default.fileExists(atPath: previous.path) {
                do {
                    try FileManager.default.removeItem(at: previous)
                    SessionLog.shared.info("creator", "Renamed \(previous.lastPathComponent) to \(url.lastPathComponent)")
                } catch {
                    SessionLog.shared.warn("creator", "Cannot remove \(previous.path) after renaming: \(error.localizedDescription)")
                }
            }
            fileURL = url
            status = "Saved to \(url.lastPathComponent)"
            SessionLog.shared.info("creator", "Saved \(url.path)")
            library = PlanLibrary.list()
            return true
        } catch {
            status = ""
            SessionLog.shared.error("creator", "Cannot save \(url.path): \(error.localizedDescription)")
            let alert = NSAlert(error: error)
            alert.runModal()
            return false
        }
    }

    private func open() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.json]
        panel.allowsMultipleSelection = false
        panel.directoryURL = PlanLibrary.directory
        guard panel.runModal() == .OK, let url = panel.url else { return }
        load(url)
    }

    private func load(_ url: URL) {
        do {
            // The core checks the file first, so the editor only ever opens a valid plan.
            let plan = try PlanLibrary.load(url)
            let json = try String(contentsOf: url, encoding: .utf8)
            guard var loaded = DraftPlan.from(json: json) else { throw PlanError.Invalid(message: "Cannot read \(url.lastPathComponent)") }
            if loaded.name.isEmpty { loaded.name = plan.name() }
            draft = loaded
            fileURL = url
            status = "Opened \(url.lastPathComponent)"
        } catch PlanError.Invalid(let message) {
            NSAlert(error: NSError(domain: "TrainPane", code: 1, userInfo: [NSLocalizedDescriptionKey: message])).runModal()
        } catch {
            NSAlert(error: error).runModal()
        }
    }

    /// To the Trash, after asking, so a slip can be undone from the Finder. The editor keeps
    /// the plan, unsaved, so it can also be saved straight back.
    private func delete(_ url: URL) {
        let alert = NSAlert()
        alert.messageText = "Delete \(url.deletingPathExtension().lastPathComponent)?"
        alert.informativeText = "The plan moves to the Trash."
        alert.addButton(withTitle: "Delete")
        alert.addButton(withTitle: "Cancel")
        alert.buttons.first?.hasDestructiveAction = true
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        do {
            try FileManager.default.trashItem(at: url, resultingItemURL: nil)
            SessionLog.shared.info("creator", "Deleted \(url.path)")
            if url.standardizedFileURL == fileURL?.standardizedFileURL {
                fileURL = nil
                status = "Deleted \(url.lastPathComponent)"
            }
        } catch {
            SessionLog.shared.error("creator", "Cannot delete \(url.path): \(error.localizedDescription)")
            NSAlert(error: error).runModal()
        }
        library = PlanLibrary.list()
    }
}

/// A plain text field in the app's style.
private struct CreatorField: View {
    let placeholder: String
    @Binding var text: String
    var size: CGFloat = 11

    var body: some View {
        TextField(placeholder, text: $text)
            .textFieldStyle(.plain)
            .font(Theme.pixel(size, .heavy))
            .foregroundStyle(Theme.ink)
            .padding(.horizontal, 7).padding(.vertical, 5)
            .background(Theme.panelDark)
            .overlay(Rectangle().stroke(Theme.ink.opacity(0.25), lineWidth: 1))
    }
}

/// The whole plan as a profile: time across, target up, ramps as slopes. Coloured by
/// how hard each moment is relative to the plan's hardest.
private struct PlanProfile: View {
    let steps: [PlanStep]
    let sport: PlanSport

    var body: some View {
        Canvas { context, size in
            guard let last = steps.last else { return }
            let total = last.cumulativeStart + last.duration
            let peak = (steps.map { max($0.startValue, $0.endValue) }.max() ?? 1) * 1.15
            guard total > 0, peak > 0 else { return }
            let inset: CGFloat = 12
            let plot = CGRect(x: inset, y: inset, width: size.width - inset * 2, height: size.height - inset * 2 - 14)
            func x(_ t: Double) -> CGFloat { plot.minX + plot.width * t / total }
            func y(_ v: Double) -> CGFloat { plot.maxY - plot.height * v / peak }

            for step in steps {
                var path = Path()
                path.move(to: CGPoint(x: x(step.cumulativeStart), y: plot.maxY))
                path.addLine(to: CGPoint(x: x(step.cumulativeStart), y: y(step.startValue)))
                path.addLine(to: CGPoint(x: x(step.cumulativeStart + step.duration), y: y(step.endValue)))
                path.addLine(to: CGPoint(x: x(step.cumulativeStart + step.duration), y: plot.maxY))
                path.closeSubpath()
                let color = Self.color(max(step.startValue, step.endValue) / peak * 1.15)
                context.fill(path, with: .color(color.opacity(step.erg || sport == .run ? 0.85 : 0.45)))
                context.stroke(path, with: .color(Theme.void), lineWidth: 1)
            }

            // A tick every 5 minutes, or every 10 or 15 on a long plan.
            let interval: Double = total > 7200 ? 900 : total > 3600 ? 600 : 300
            var t = 0.0
            while t <= total + 0.5 {
                context.draw(
                    Text(formatDuration(Int(t))).font(Theme.pixel(9, .heavy)).foregroundColor(Theme.inkFaint),
                    at: CGPoint(x: x(t), y: plot.maxY + 9)
                )
                t += interval
            }
            let label = sport == .bike ? "\(Int(peak / 1.15)) W PEAK" : "\(Self.pace(peak / 1.15)) /MI FASTEST"
            context.draw(
                Text(label).font(Theme.pixel(9, .black)).foregroundColor(Theme.inkMuted),
                at: CGPoint(x: plot.maxX - 4, y: plot.minY + 4), anchor: .topTrailing
            )
        }
    }

    private static func color(_ intensity: Double) -> Color {
        switch intensity {
        case ..<0.55: return Theme.cyan
        case ..<0.75: return Theme.lime
        case ..<0.9: return Theme.amber
        default: return Theme.magenta
        }
    }

    private static func pace(_ mps: Double) -> String {
        guard mps > 0 else { return "—" }
        let seconds = Int((1_609.344 / mps).rounded())
        return String(format: "%d:%02d", seconds / 60, seconds % 60)
    }
}
