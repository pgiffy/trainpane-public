import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

private func pacePerMile(speedMps: Double) -> String {
    guard speedMps > 0 else { return "—" }
    let totalSeconds = Int((1609.344 / speedMps).rounded())
    return String(format: "%02d:%02d", totalSeconds / 60, totalSeconds % 60)
}
extension PanelID {
    var tint: Color {
        switch self {
        case .pace: return Theme.cyan
        case .mileage: return Theme.violet
        case .incline: return Theme.amber
        case .power: return Color(hex: 0xFF9B2E)
        case .cadence: return Theme.magenta
        case .heartRate: return Color(hex: 0xFF4B4B)
        case .workout: return Theme.lime
        case .engine: return Color(hex: 0x2FE0C8)
        case .plan: return Theme.amber
        case .erg: return Color(hex: 0x5C6BFF)
        case .ftp: return Theme.lime
        }
    }

    /// The panel's name when it has no live content to title it, as in the Removed list.
    var name: String {
        switch self {
        case .pace: return "Pace"
        case .mileage: return "Distance"
        case .incline: return "Incline"
        case .power: return "Power"
        case .cadence: return "Cadence"
        case .heartRate: return "Heart rate"
        case .workout: return "Elapsed"
        case .engine: return "Engine"
        case .plan: return "Plan"
        case .erg: return "Erg"
        case .ftp: return "FTP"
        }
    }

    /// Block glyphs instead of SF Symbols: vector icons read too modern next to bitmap type.
    var glyph: String {
        switch self {
        case .pace: return "»"
        case .mileage: return "▤"
        case .incline: return "◤"
        case .power: return "≡"
        case .cadence: return "◍"
        case .heartRate: return "♥"
        case .workout: return "★"
        case .engine: return "◷"
        case .plan: return "▦"
        case .erg: return "◈"
        case .ftp: return "▲"
        }
    }
}

struct PanelContent {
    let title: String
    let value: String
    var unit: String = ""
    /// Optional second line under the value. The plan and workout panes use it for
    /// session context beyond the headline number.
    var detail: String = ""
    /// Optional 0…1 progress bar along the bottom edge of the tile.
    var progress: Double? = nil
    /// Optional second, smaller clock at the trailing end of the value row (the workout
    /// pane's countdown of the current plan step).
    var clock: PanelClock? = nil
    /// Present only on panels with an inline on/off control (currently just ERG).
    /// `PanelTile` renders it as a small switch in the title bar.
    var toggle: PanelToggle? = nil
    /// Optional −/+ buttons in the title bar (manual ERG target).
    var nudge: PanelNudge? = nil
    /// Optional segmented choice in the title bar (distance units).
    var segments: PanelSegments? = nil
    /// Optional press-and-hold key in the title bar (the Plan pane's SHOW, for a plan that
    /// hides its clock).
    var peek: ClockPeek? = nil
    /// Optional dropdown sections hung below the tile (the plan's step list).
    var sections: [PanelSection] = []
}

/// A collapsible list hung below a panel, for detail the fixed-size tile has no room for.
/// Collapsed it is a one-line strip under the tile; expanded, its rows drop down beneath
/// it. Either way the tile itself keeps its size and position.
struct PanelSection: Identifiable {
    /// Stable per panel: keys the section's open/closed state across refreshes.
    let id: String
    let title: String
    /// Shown on the strip next to the title, so the collapsed section still says something.
    var summary: String = ""
    let rows: [PanelSectionRow]
}

struct PanelSectionRow: Identifiable {
    enum State { case plain, done, current }

    let id: Int
    let label: String
    let value: String
    var state: State = .plain
}

/// Inline segmented control rendered in a panel's title bar; the selected label is lit.
struct PanelSegments {
    let labels: [String]
    let selected: Int
    let select: (Int) -> Void
}

/// A small labelled clock beside a panel's headline value.
struct PanelClock {
    let label: String
    let value: String
}

/// Inline −/+ pair rendered in a panel's title bar.
struct PanelNudge {
    let decrement: () -> Void
    let increment: () -> Void
}

/// Inline on/off control rendered in a panel's title bar.
struct PanelToggle {
    var isOn: Bool
    let action: () -> Void
}

private func elapsedString(_ interval: TimeInterval) -> String {
    let total = Int(interval)
    let h = total / 3600, m = (total % 3600) / 60, sec = total % 60
    return h > 0 ? String(format: "%d:%02d:%02d", h, m, sec) : String(format: "%02d:%02d", m, sec)
}

/// ERG widget state, assembled from `SensorStore` fields that live outside
/// `SensorSnapshot` — BLE control-point state, not sensor telemetry.
struct ErgReadout {
    var available: Bool
    var engaged: Bool
    var targetWatts: Int
    /// True when no plan is driving the trainer, so the target is the rider's to set.
    var manual: Bool
    /// With a plan: the rider's −/+ on its targets, in watts.
    var offset: Int = 0
    var onToggle: () -> Void
    var onAdjust: (Int) -> Void
    /// The virtual gear, when ERG is off and the gears drive the trainer instead.
    var gear: Int?
    var onShift: (Int) -> Void
}

/// Distance unit preference, owned by the view (persisted there) and switched from the
/// distance panel's title bar.
struct DistanceUnits {
    var km: Bool
    var setKm: (Bool) -> Void
}

/// The plan pane's step-change chime, switched from its title bar.
struct StepSound {
    var on: Bool
    var toggle: () -> Void
}

/// For a plan with `hideClock`: whether the athlete is holding the Plan pane's SHOW key,
/// which brings its time and distance left back for as long as it is held.
struct ClockPeek {
    var held: Bool
    var hold: (Bool) -> Void
}

/// The START/PAUSE key for a workout with no movement sensor, which runs on the athlete's
/// word instead of on pace, power or heart rate.
struct ManualClock {
    var toggle: () -> Void
}

func panelContent(_ id: PanelID, _ s: SensorSnapshot, erg: ErgReadout, units: DistanceUnits, sound: StepSound, peek: ClockPeek, clock: ManualClock) -> PanelContent? {
    guard var content = sensorPanelContent(id, s, erg: erg, units: units, sound: sound, peek: peek) else { return nil }
    // With no movement sensor, the Elapsed and Engine panes both carry the key, so the clock
    // can be started and paused from whichever one the athlete keeps on screen.
    if s.workoutActive, s.manualClock, id == .workout || id == .engine {
        content.segments = PanelSegments(labels: [s.manualRunning ? "PAUSE" : "START"], selected: s.manualRunning ? -1 : 0) { _ in clock.toggle() }
    }
    return content
}

private func sensorPanelContent(_ id: PanelID, _ s: SensorSnapshot, erg: ErgReadout, units: DistanceUnits, sound: StepSound, peek: ClockPeek) -> PanelContent? {
    // A plan that hides its clock keeps what's left of the step and of the plan out of
    // sight until it is done, unless SHOW is held. The step itself (name, ordinal, target,
    // what's next) always shows.
    let hidden = s.planActive && s.planHideClock && !s.planFinished && !peek.held
    switch id {
    case .pace:
        return s.hasPace ? PanelContent(title: "Pace", value: pacePerMile(speedMps: s.speedMps), unit: "/mi") : nil
    case .mileage:
        // Shown while treadmill data flows, and kept through a dropped link mid-workout.
        guard s.hasDistance || (s.workoutActive && s.workoutMode == .running) else { return nil }
        let value = s.distanceMeters / (units.km ? 1_000 : 1_609.344)
        return PanelContent(
            title: "Distance",
            value: String(format: "%.2f", value),
            unit: units.km ? "km" : "mi",
            detail: s.distanceFromMachine ? "from treadmill" : "calculated from pace",
            segments: PanelSegments(labels: ["MI", "KM"], selected: units.km ? 1 : 0) { units.setKm($0 == 1) }
        )
    case .incline:
        return s.hasIncline ? PanelContent(title: "Incline", value: String(format: "%.1f", s.inclinePercent), unit: "%") : nil
    case .power:
        return s.hasPower ? PanelContent(title: "Power · 3s", value: String(format: "%.0f", s.powerDisplayWatts), unit: "W") : nil
    case .cadence:
        return s.hasCadence ? PanelContent(title: "Cadence", value: String(format: "%.0f", s.cadenceRPM), unit: "rpm") : nil
    case .heartRate:
        return s.hasHeartRate ? PanelContent(title: "Heart rate", value: String(format: "%.0f", s.heartRateBPM), unit: "bpm") : nil
    case .workout:
        // Elapsed time for both sports; distance lives in its own panel.
        guard s.workoutActive else { return nil }
        let title = "Elapsed"
        let value = elapsedString(s.workoutElapsed)
        let unit = ""
        // No plan: the second line is the other clock — working time.
        guard s.planActive else {
            return PanelContent(title: title, value: value, unit: unit, detail: "\(elapsedString(s.workoutEngineElapsed)) working")
        }
        // With a plan running, this pane locates the athlete in the *whole* session —
        // step ordinal, overall time left, overall progress bar — plus a countdown of the
        // current step beside the elapsed clock. The plan pane owns the step's target.
        let ordinal = "\(s.planStepIndex + 1)/\(s.planStepCount)"
        if s.planFinished {
            return PanelContent(title: title, value: value, unit: unit, detail: "plan done · \(ordinal)", progress: 1)
        }
        if hidden {
            return PanelContent(title: title, value: value, unit: unit, detail: "step \(ordinal) · clock hidden")
        }
        return PanelContent(
            title: title,
            value: value,
            unit: unit,
            detail: "step \(ordinal) · \(elapsedString(s.planRemainingOverall)) left overall",
            progress: s.planOverallFraction,
            // Plan time is engine time, so the countdown freezes with the engine; the label
            // says so rather than leaving a stopped clock to look broken.
            clock: planStepClock(s)
        )
    case .engine:
        // Created by starting a workout; the unit slot doubles as the run/hold state.
        guard s.workoutActive else { return nil }
        return PanelContent(
            title: "Engine",
            value: elapsedString(s.workoutEngineElapsed),
            unit: s.engineRunning ? "live" : "hold"
        )
    case .plan:
        // Appears with a plan and disappears with it, the same way Engine appears with a
        // workout. A plan-less workout simply has no plan pane.
        guard s.workoutActive, s.planActive, let mode = s.workoutMode else { return nil }
        let ordinal = "\(s.planStepIndex + 1)/\(s.planStepCount)"
        let steps = planStepsSection(s, mode: mode)
        let chime = PanelSegments(labels: ["SOUND"], selected: sound.on ? 0 : -1) { _ in sound.toggle() }
        if s.planFinished {
            return PanelContent(title: "Plan · done", value: "DONE", detail: s.planName, progress: 1, segments: chime, sections: steps)
        }
        let step = s.planStepName.isEmpty ? "Step" : s.planStepName
        func target(_ value: Double) -> String {
            switch mode {
            case .biking: return "\(Int(value.rounded())) W"
            case .running: return "\(pacePerMile(speedMps: value)) /mi"
            case .mockSwim: return ""
            }
        }
        // The step's time (or distance) left is the clock beside the target. It freezes
        // with the engine, and the label says so rather than leaving a stopped clock to look
        // broken.
        let clock = hidden ? nil : planStepClock(s)
        let progress = hidden ? nil : s.planStepFraction
        // Held, not toggled: the clock is back only while the key is down.
        let show = s.planHideClock ? ClockPeek(held: peek.held, hold: peek.hold) : nil
        // A step with no target is ridden by feel: there is no number to show or to hold.
        let open = { (index: Int) in s.planSteps.indices.contains(index) && s.planSteps[index].open }
        let detail = open(s.planStepIndex + 1) ? "next by feel" : s.planNextTarget.map { "next \(target($0))" } ?? "last step"
        switch mode {
        case .biking:
            return PanelContent(
                title: "\(step) · \(ordinal)",
                value: open(s.planStepIndex) ? "FEEL" : String(format: "%.0f", s.planTarget),
                unit: open(s.planStepIndex) ? "" : "W",
                detail: detail,
                progress: progress,
                clock: clock,
                segments: chime,
                peek: show,
                sections: steps
            )
        case .running:
            return PanelContent(
                title: "\(step) · \(ordinal)",
                value: pacePerMile(speedMps: s.planTarget),
                unit: "/mi",
                detail: detail,
                progress: progress,
                clock: clock,
                segments: chime,
                peek: show,
                sections: steps
            )
        case .mockSwim:
            // Plans are bike or run only, so a mock swim never has one.
            return nil
        }
    case .ftp:
        // Appears with the first FTP test result and stays until the app quits.
        guard let ftp = s.ftpResult else { return nil }
        let window = ftp.windowSeconds >= 60 ? "\(ftp.windowSeconds / 60) min" : "\(ftp.windowSeconds) s"
        return PanelContent(
            title: "FTP",
            value: "\(ftp.ftpWatts)",
            unit: "W",
            detail: "\(Int((ftp.factor * 100).rounded()))% of \(Int(ftp.bestWatts.rounded())) W best \(window)"
        )
    case .erg:
        // A run has no ERG widget. With no workout running it shows the gears alone.
        guard erg.available, !s.workoutActive || s.workoutMode == .biking else { return nil }
        if !erg.engaged, let gear = erg.gear {
            // ERG off: the trainer rides like a road and the gears set how hard.
            return PanelContent(
                title: "Erg off · gear",
                value: "\(gear)",
                unit: "of \(virtualGearCount())",
                detail: "− / = or ride shifters",
                // ERG holds watts for a workout, so it can only be switched on during one.
                toggle: s.workoutActive ? PanelToggle(isOn: false, action: erg.onToggle) : nil,
                nudge: PanelNudge(decrement: { erg.onShift(-1) }, increment: { erg.onShift(1) })
            )
        }
        guard s.workoutActive else { return nil }
        let value = erg.engaged ? "\(erg.targetWatts)" : "OFF"
        let unit = erg.engaged ? "W" : ""
        return PanelContent(
            title: "Erg",
            value: value,
            unit: unit,
            // With a plan, −/+ move its targets; the detail says by how much.
            detail: erg.engaged && !erg.manual ? (erg.offset == 0 ? "plan" : String(format: "plan %+d W", erg.offset)) : "",
            toggle: PanelToggle(isOn: erg.engaged, action: erg.onToggle),
            nudge: erg.engaged
                ? PanelNudge(decrement: { erg.onAdjust(-5) }, increment: { erg.onAdjust(5) })
                : nil
        )
    }
}

/// What's left of the current step: distance for a step measured by distance (in metres
/// when the plan gave it in metres, else miles), else time.
private func planStepClock(_ s: SensorSnapshot) -> PanelClock {
    let inMeters = s.planSteps.indices.contains(s.planStepIndex) && s.planSteps[s.planStepIndex].inMeters
    let value = s.planRemainingMeters.map {
        inMeters ? String(format: "%.0f m", $0) : String(format: "%.2f mi", $0 / metersPerMile)
    } ?? elapsedString(s.planRemaining)
    return PanelClock(label: s.engineRunning ? "step left" : "step · hold", value: value)
}

/// The whole plan as a dropdown: every step (repeats expanded) with its length and target,
/// steps behind the cursor marked done and the current one lit.
private func planStepsSection(_ s: SensorSnapshot, mode: WorkoutMode) -> [PanelSection] {
    guard !s.planSteps.isEmpty else { return [] }
    func target(_ value: Double) -> String {
        switch mode {
        case .biking: return "\(Int(value.rounded()))"
        case .running: return pacePerMile(speedMps: value)
        case .mockSwim: return ""
        }
    }
    let unit = mode == .biking ? "W" : "/mi"
    let rows = s.planSteps.enumerated().map { index, step in
        let targets = step.open ? "by feel"
            : step.startValue == step.endValue ? "\(target(step.startValue)) \(unit)"
            : "\(target(step.startValue))→\(target(step.endValue)) \(unit)"
        let state: PanelSectionRow.State =
            s.planFinished || index < s.planStepIndex ? .done : index == s.planStepIndex ? .current : .plain
        return PanelSectionRow(
            id: index,
            label: step.name ?? "Step \(index + 1)",
            value: "\(step.untilMeters.map { "to \(formatMiles($0 / metersPerMile)) mi" } ?? step.distanceMeters.map { step.inMeters ? "\(formatMeters($0)) m" : "\(formatMiles($0 / metersPerMile)) mi" } ?? elapsedString(step.duration)) · \(targets)",
            state: state
        )
    }
    let summary = s.planFinished ? "done" : "\(s.planStepIndex + 1)/\(s.planStepCount)"
    return [PanelSection(id: "steps", title: "Steps", summary: summary, rows: rows)]
}
