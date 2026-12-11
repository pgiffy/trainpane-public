import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

private enum BLEUUID {
    static let treadmillService = CBUUID(string: "1826")
    static let treadmillData = CBUUID(string: "2ACD")
    static let indoorBikeData = CBUUID(string: "2AD2")
    static let runningService = CBUUID(string: "1814")
    static let runningMeasurement = CBUUID(string: "2A53")
    static let cyclingPowerService = CBUUID(string: "1818")
    static let cyclingPowerMeasurement = CBUUID(string: "2A63")
    static let cyclingSpeedService = CBUUID(string: "1816")
    static let cyclingSpeedMeasurement = CBUUID(string: "2A5B")
    static let heartRateService = CBUUID(string: "180D")
    static let heartRateMeasurement = CBUUID(string: "2A37")
    static let fitnessMachineControlPoint = CBUUID(string: "2AD9")
    /// Zwift Ride handlebar controls. The Ride advertises `FC82`; older Zwift controllers
    /// use the long custom service. Both carry the same three characteristics.
    static let zwiftRideService = CBUUID(string: "FC82")
    static let zwiftService = CBUUID(string: "00000001-19CA-4651-86E5-FA29DCDD09D1")
    static let zwiftAsync = CBUUID(string: "00000002-19CA-4651-86E5-FA29DCDD09D1")
    static let zwiftSyncRx = CBUUID(string: "00000003-19CA-4651-86E5-FA29DCDD09D1")
    static let zwiftSyncTx = CBUUID(string: "00000004-19CA-4651-86E5-FA29DCDD09D1")
    /// Device Information: who made the device and what firmware it runs, for equipment
    /// reports and the log. The serial number (`2A25`) is left alone.
    static let deviceInformation = CBUUID(string: "180A")
    static let deviceInfoFields: [CBUUID: DeviceInfoField] = [
        CBUUID(string: "2A29"): .manufacturer,
        CBUUID(string: "2A24"): .model,
        CBUUID(string: "2A26"): .firmware,
        CBUUID(string: "2A27"): .hardware,
        CBUUID(string: "2A28"): .software,
    ]

    /// Services matched when asking the system which peripherals are already connected.
    /// `retrieveConnectedPeripherals` has no wildcard, so this is a breadth list: the
    /// fitness profiles plus the generic services almost every BLE peripheral exposes.
    /// Classic Bluetooth accessories (audio, HID over BR/EDR) are invisible to
    /// CoreBluetooth and cannot appear here at all.
    static let systemConnected = [
        treadmillService,
        cyclingPowerService,
        cyclingSpeedService,
        heartRateService,
        runningService,
        zwiftRideService,
        CBUUID(string: "1800"), // Generic Access
        CBUUID(string: "1801"), // Generic Attribute
        CBUUID(string: "1805"), // Current Time
        CBUUID(string: "180A"), // Device Information
        CBUUID(string: "180F"), // Battery
        CBUUID(string: "1812"), // HID over GATT
        CBUUID(string: "181C")  // User Data
    ]
}
enum DeviceFilter {
    /// Lists every named Bluetooth device, not just recognized fitness equipment.
    static let showAllKey = "showAllDevices"

    /// What is offered is the core's call (`deviceAccepted`); this only finds the name,
    /// which may come from the peripheral or only from its advertisement, and the
    /// services the advertisement lists (including ones that overflowed it).
    static func accepts(_ peripheral: CBPeripheral, advertisementData: [String: Any]) -> Bool {
        let services = (advertisementData[CBAdvertisementDataServiceUUIDsKey] as? [CBUUID] ?? [])
            + (advertisementData[CBAdvertisementDataOverflowServiceUUIDsKey] as? [CBUUID] ?? [])
        return deviceAccepted(
            name: peripheral.name ?? advertisementData[CBAdvertisementDataLocalNameKey] as? String,
            advertisedServices: services.map(\.uuidString),
            showAll: UserDefaults.standard.bool(forKey: showAllKey)
        )
    }
}

/// Short hex for the log, e.g. `0C 00 E8 03`.
private func hex(_ bytes: [UInt8]) -> String {
    bytes.map { String(format: "%02X", $0) }.joined(separator: " ")
}

struct SensorSnapshot {
    var speedMps = 0.0
    /// The one distance readout. During a workout it counts from the workout's start;
    /// otherwise from when the link came up — never the treadmill's lifetime total.
    var distanceMeters = 0.0
    /// True when `distanceMeters` comes from the treadmill's FTMS total-distance field,
    /// false when it is integrated from speed because the machine does not send it.
    var distanceFromMachine = false
    var cadenceRPM = 0.0
    var powerWatts = 0.0
    /// What the Power panel shows: the mean of the last 3 seconds (`PowerSmoother`).
    /// Everything else — ERG, the engine clock, the recording — reads `powerWatts`.
    var powerDisplayWatts = 0.0
    var inclinePercent = 0.0
    var heartRateBPM = 0.0
    var hasPace = false
    var hasIncline = false
    var hasPower = false
    var hasCadence = false
    var hasDistance = false
    var hasHeartRate = false
    var workoutActive = false
    var workoutMode: WorkoutMode? = nil
    var workoutElapsed: TimeInterval = 0
    /// Time the athlete was actually working: accumulates only while pace (running),
    /// power (biking) or heart rate (mock swim) is live and non-zero.
    var workoutEngineElapsed: TimeInterval = 0
    /// When the current workout started, so the Landscape panel can draw the same hills
    /// for the whole workout, however often it is closed and reopened.
    var workoutStartedAt: Date? = nil
    /// How far the workout has travelled through the Landscape scenery: the run's distance,
    /// or a ride's virtual distance from power. Counted here, not by the panel, so it covers
    /// the whole workout even while the panel is closed. Display only.
    var workoutLandscapeMeters = 0.0
    var engineRunning = false
    /// No movement sensor for the workout's mode (pace for a run, power for a ride, heart
    /// rate for a mock swim), so the athlete starts and pauses the clock by hand instead.
    var manualClock = false
    /// With `manualClock`: whether the athlete has the clock running.
    var manualRunning = false
    /// Plan readout. Every field is derived from `workoutEngineElapsed` and the workout's
    /// distance, so the plan pane parks with the engine instead of running on its own clock.
    var planActive = false
    var planName = ""
    var planStepName = ""
    var planStepIndex = 0
    var planStepCount = 0
    /// Watts for a ride, metres per second for a run.
    var planTarget = 0.0
    var planNextTarget: Double? = nil
    var planRemaining: TimeInterval = 0
    /// Metres left in a step measured by distance; nil for a timed step.
    var planRemainingMeters: Double? = nil
    var planStepFraction = 0.0
    var planFinished = false
    /// The plan's `hideClock`: the panes keep its time and distance left out of sight until
    /// it is done, except while the athlete holds the Plan pane's SHOW key.
    var planHideClock = false
    /// Engine seconds left in the whole plan (distance steps at their own pace) and how far
    /// through it the athlete is. Lets the workout pane show where the athlete sits in the
    /// whole session, not just the current step.
    var planRemainingOverall: TimeInterval = 0
    var planOverallFraction = 0.0
    /// Every step of the plan, repeats expanded, for the Plan pane's step list. Set once
    /// when the plan starts: the plan never changes mid-workout.
    var planSteps: [PlanStep] = []
    /// The latest FTP test result, for the FTP panel. Kept until the app quits: starting
    /// another workout or losing a link does not clear it.
    var ftpResult: FtpEstimate? = nil
}

@MainActor
final class SensorStore: NSObject, ObservableObject {
    @Published var snapshot = SensorSnapshot()
    /// Every connection state change passes through here, so this one observer puts the
    /// whole connect/scan/fail story in the session log.
    @Published var status = "Bluetooth starting…" {
        didSet { if status != oldValue { SessionLog.shared.info("status", status) } }
    }
    @Published var peripherals: [CBPeripheral] = []
    /// Peripherals the system already had a link to when the last scan started —
    /// typically owned by another app on this Mac. `CBPeripheral.state` cannot show
    /// this: it only reports connections belonging to *this* process.
    @Published var systemConnectedIDs: Set<UUID> = []
    /// Identifiers of every peripheral this app currently holds a link to. The app can
    /// own several at once — a treadmill plus a heart-rate strap, say — so this is a set,
    /// not a single id, and the device list reads it to mark exactly which rows are ours.
    @Published var connectedIDs: Set<UUID> = []
    @Published var ergAvailable = false
    /// Trainer control-point progress and responses. Not shown in the ERG panel; it exists
    /// for the session log.
    @Published var ergStatus = "Connect a trainer to enable ERG" {
        didSet { if ergStatus != oldValue { SessionLog.shared.info("erg", ergStatus) } }
    }
    @Published var ergEngaged = false
    /// The virtual gear, 1…`virtualGearCount()`, used while ERG is off on a ride or with no
    /// workout running (see `core/src/gearing.rs`). It carries from one ride to the next.
    @Published private(set) var gear = Int(virtualGearDefault())
    /// The trainer's own wheel speed from Indoor Bike Data, which the gear's grade depends on.
    private var trainerSpeedMps: Double?
    /// The grade last sent in simulation mode; nil while the trainer isn't being geared.
    private var simGrade: Double?
    private var simSentAt = Date.distantPast
    @Published var ergTargetWatts = 150
    /// The rider's −/+ on a plan's ERG targets, for the rest of the workout.
    @Published private(set) var ergOffsetWatts = 0
    /// The finished workout waiting to be pushed, if any.
    @Published var pendingPush: WorkoutRecording?
    @Published var pushStatus = "" {
        didSet { if !pushStatus.isEmpty, pushStatus != oldValue { SessionLog.shared.info("push", pushStatus) } }
    }
    /// The plan driving the running workout, if one was started from a file.
    @Published var plan: WorkoutPlan?
    /// Chime when the plan moves to its next step, and when it finishes. Remembered; on
    /// unless turned off from the plan pane.
    @Published var stepSound = UserDefaults.standard.object(forKey: "planStepSound") as? Bool ?? true {
        didSet { UserDefaults.standard.set(stepSound, forKey: "planStepSound") }
    }
    /// The step last chimed for (the step count once finished); nil until the plan's first update.
    private var chimedStep: Int?
    /// Some plan ran during this workout, even if it was left for a free ride.
    private var workoutFollowedPlan = false
    /// Steering from a paired Zwift Ride: −1 left, 0 straight, 1 right. Read by the
    /// Territory panel alongside the keyboard.
    @Published var rideSteer: Int8 = 0
    /// Counts presses of the Zwift Ride's autopilot button (Y), for the Territory panel
    /// to toggle autopilot on each change.
    @Published private(set) var rideAutopilotPresses = 0
    /// Buttons last reported held by each Zwift controller, so a press counts once and
    /// only changes are logged.
    private var ridePressed: [UUID: UInt32] = [:]
    /// Zwift controllers connected: with a left and a right one, the side picks the
    /// shift direction (`zwiftRideShift`).
    private var rideControllers: Set<UUID> = []
    /// Set when a ramp test is over, so the FTP sheet opens with the result; cleared when
    /// the sheet closes.
    @Published var ftpPrompt: FtpEstimate?
    /// Watches a running ramp test for the rider giving up; nil for any other workout.
    private var rampWatch: RampTestWatch?
    private let powerSmoother = PowerSmoother()
    /// When a heart rate last arrived, from a strap or a machine.
    private var lastHeartRate: Date?
    /// Keeps the power and heart-rate readouts honest when no workout is ticking.
    private var readoutTimer: Timer?

    /// What each device is and how the workout used it, for equipment reports.
    let equipment = EquipmentLog()
    /// Share equipment reports with TrainPane when a workout is pushed or trashed. Off
    /// until the athlete turns it on in the push popover.
    @Published var shareEquipmentReports = UserDefaults.standard.bool(forKey: "shareEquipmentReports") {
        didSet { UserDefaults.standard.set(shareEquipmentReports, forKey: "shareEquipmentReports") }
    }

    /// Which dropped devices are being reconnected, and whether manual ERG comes back with
    /// the trainer (`core/src/links.rs`). The workout keeps running meanwhile; engine time
    /// simply holds without their data.
    private let links = LinkSupervisor()

    private var central: CBCentralManager!
    /// Devices the athlete connected and hasn't disconnected, kept across launches so the
    /// next launch links them again on its own. Dropped links and quitting keep them.
    private static let rememberedKey = "rememberedDevices"
    private var remembered = Set(UserDefaults.standard.stringArray(forKey: rememberedKey) ?? []) {
        didSet { UserDefaults.standard.set(Array(remembered).sorted(), forKey: Self.rememberedKey) }
    }
    /// Remembered devices asked for at launch and not linked yet. CoreBluetooth holds the
    /// request until the device turns up, so a treadmill switched on after the app opens
    /// still connects. They join `connectedPeripherals` only once linked, so the device key
    /// doesn't claim a device that isn't there.
    private var awaitingRemembered: [UUID: CBPeripheral] = [:]
    private var restoredRemembered = false
    /// Live peripherals this process owns, keyed by identifier.
    private var connectedPeripherals: [UUID: CBPeripheral] = [:]
    private var controlPoint: CBCharacteristic?
    /// The peripheral whose control point we hold, so an ERG write reaches the trainer
    /// even when several devices are connected at once.
    private var controlPeripheral: CBPeripheral?
    /// Machine total or integrated speed, counted from the workout's start and never
    /// running backwards over a console reset or a dropped link.
    private let distance = DistanceTracker()
    private let landscapeTravel = LandscapeTravel()
    private var workoutStartDate: Date?
    private var workoutLastTick: Date?
    private var workoutTimer: Timer?
    /// When a decoded reading last arrived, from any transport.
    private var lastTelemetry: Date?
    /// When treadmill data last arrived. A KICKR RUN also reports as a footpod, on a
    /// distance counter of its own; while the treadmill talks, the footpod only adds cadence.
    private var lastTreadmillData: Date?
    private var loggedFootpodSkip = false
    private var recording: WorkoutRecording?
    private var recordingLastSample: Date?
    /// Readings older than this count as no signal, so engine time pauses.
    private static let telemetryTimeout: TimeInterval = 3
    /// When each movement signal last arrived. A mode whose signal has been silent this
    /// long has no movement sensor, and its clock goes manual. Longer than the telemetry
    /// timeout, so a footpod that goes quiet while the athlete stands still keeps control.
    private var lastPaceSignal: Date?
    private var lastPowerSignal: Date?
    private var lastPulseSignal: Date?
    private static let movementSensorTimeout: TimeInterval = 10
    /// Decides what the running plan writes to the trainer.
    private let planErg = PlanErgDriver()
    /// Manual override from the ERG widget's toggle: `nil` means the plan drives ERG
    /// exactly as the file wrote it; `true`/`false` pin it on or off regardless of the
    /// current step, until the workout stops or the toggle is pressed again.
    private var ergManualOverride: Bool?


    override init() {
        super.init()
        central = CBCentralManager(delegate: self, queue: nil)
        readoutTimer = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.refreshReadouts() }
        }
        // − and = shift gears on a geared ride, unless something that types has focus.
        NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            let delta = [27: -1, 24: 1][Int(event.keyCode)]
            guard let delta, event.modifierFlags.isDisjoint(with: [.command, .control, .option]) else { return event }
            let taken = MainActor.assumeIsolated { () -> Bool in
                guard let self, self.gearingActive, NSApp.keyWindow?.typingHasFocus != true else { return false }
                self.shiftGear(delta)
                return true
            }
            return taken ? nil : event
        }
    }

    /// `dropped`: the device or the radio ended the link, not the athlete or the app.
    fileprivate func clearPeripheralConnection(_ peripheral: CBPeripheral, status: String, dropped: Bool = false) {
        let id = peripheral.identifier
        guard connectedPeripherals[id] != nil else { return }
        equipment.disconnected(id: id.uuidString, dropped: dropped, now: Self.clock)
        connectedPeripherals[id] = nil
        connectedIDs.remove(id)
        systemConnectedIDs.remove(id)
        // A controller that drops mid-turn must not leave the rider turning forever.
        rideSteer = 0
        ridePressed[id] = nil
        rideControllers.remove(id)
        // If this device carried the trainer control point, ERG leaves with it.
        if controlPeripheral?.identifier == id {
            // A dropped trainer forgets it was being controlled; the plan driver and the
            // gears must forget too, so both write afresh once it's back.
            links.trainerLost(dropped: dropped, workoutActive: snapshot.workoutActive, ergEngaged: ergEngaged, planRunning: plan != nil)
            _ = planErg.release(reason: dropped ? "Trainer dropped — ERG resumes when it reconnects" : "Trainer disconnected")
            simGrade = nil
            controlPoint = nil
            controlPeripheral = nil
            ergAvailable = false
            ergEngaged = false
            ergStatus = "Connect a trainer to enable ERG"
        }
        // Drop this link's readings so its panels clear instead of freezing on the last
        // value. Any peripheral still connected repaints its own fields within a packet
        // or two; if this was the last link, everything simply stays cleared.
        resetTelemetry()
        // A drop mid-workout is reconnected, not the end of the workout.
        if links.linkLost(id: id.uuidString, dropped: dropped, workoutActive: snapshot.workoutActive, now: Self.clock) {
            reconnect(peripheral)
            return
        }
        // The last link leaving ends the workout — nothing is left to drive it.
        if links.workoutShouldEnd(liveLinks: UInt32(connectedPeripherals.count)) {
            stopWorkout()
        }
        self.status = status
    }

    /// Asks for the link again and keeps the workout going. CoreBluetooth waits for the
    /// device to come back however long that takes; the workout tick gives up on it once
    /// the core says the wait has run out.
    private func reconnect(_ peripheral: CBPeripheral) {
        SessionLog.shared.info("ble", "Reconnecting to \(peripheral.name ?? "sensor")")
        connect(peripheral)
        status = "Reconnecting to \(peripheral.name ?? "sensor")…"
    }

    /// Devices waited for too long count as disconnected.
    private func giveUpOnExpiredLinks() {
        for id in links.expired(now: Self.clock) {
            guard let uuid = UUID(uuidString: id), let peripheral = connectedPeripherals[uuid] else { continue }
            SessionLog.shared.warn("ble", "\(peripheral.name ?? "sensor") didn't come back in \(Int(linkGiveUpSeconds() / 60)) minutes")
            central.cancelPeripheralConnection(peripheral)
            clearPeripheralConnection(peripheral, status: "Lost \(peripheral.name ?? "sensor")")
        }
    }

    /// Drops this app's link to `peripheral`. A link owned by another process is
    /// untouchable from here — only its owner can release it.
    func disconnect(_ peripheral: CBPeripheral) {
        // Disconnecting on purpose means don't bring it back next launch.
        remembered.remove(peripheral.identifier.uuidString)
        guard let live = connectedPeripherals[peripheral.identifier] else { return }
        links.cancel(id: peripheral.identifier.uuidString)
        // Release the trainer while the link is still up, if this is the one we drive.
        if controlPeripheral?.identifier == peripheral.identifier, controlPoint != nil {
            send(encodeStop())
        }
        central.cancelPeripheralConnection(live)
        clearPeripheralConnection(peripheral, status: "Disconnected \(peripheral.name ?? "sensor")")
    }

    func scan() {
        guard central.state == .poweredOn else { return }
        // Peripherals another app on this Mac already holds may have stopped advertising,
        // so they would never arrive through didDiscover. Ask the system for them directly.
        // These are listed whatever their name: seeing every live link is the point,
        // including whatever is currently holding the trainer.
        let alreadyConnected = central.retrieveConnectedPeripherals(withServices: BLEUUID.systemConnected)
        peripherals = alreadyConnected
        systemConnectedIDs = Set(alreadyConnected.map(\.identifier))
        status = "Scanning…"
        central.scanForPeripherals(withServices: nil, options: [CBCentralManagerScanOptionAllowDuplicatesKey: false])
    }

    /// True while this process holds anything that must be released before exiting.
    var needsQuitTeardown: Bool { !connectedPeripherals.isEmpty }

    /// Releases the trainer from ERG, then drops every link. The FTMS Stop has to go out
    /// while the connection is still up, so teardown waits briefly for the write to land.
    func beginQuitTeardown(completion: @escaping @MainActor () -> Void) {
        if ergAvailable, controlPoint != nil {
            ergStatus = "Stopping ERG…"
            send(encodeStop())
        }
        SessionLog.shared.info("app", "Quitting — releasing \(connectedPeripherals.count) link(s)")
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.4) {
            MainActor.assumeIsolated {
                self.shutdown()
                completion()
            }
        }
    }

    /// Drops every live link this process owns. Called on app termination so the
    /// trainer is released immediately instead of waiting for the OS to reap us.
    func shutdown() {
        if central?.isScanning == true { central.stopScan() }
        for peripheral in connectedPeripherals.values {
            central.cancelPeripheralConnection(peripheral)
        }
        for peripheral in awaitingRemembered.values {
            central.cancelPeripheralConnection(peripheral)
        }
        awaitingRemembered.removeAll()
        connectedPeripherals.removeAll()
        connectedIDs.removeAll()
        controlPoint = nil
        controlPeripheral = nil
        ergAvailable = false
        ergEngaged = false
        workoutTimer?.invalidate()
        workoutTimer = nil
    }

    /// Adds a link to `peripheral`, keeping any links the app already holds — the app
    /// supports several sensors at once. A workout in progress keeps running, so a strap
    /// that joins late does not restart the clock.
    func connect(_ peripheral: CBPeripheral) {
        central.stopScan()
        awaitingRemembered[peripheral.identifier] = nil
        remembered.insert(peripheral.identifier.uuidString)
        connectedPeripherals[peripheral.identifier] = peripheral
        connectedIDs.insert(peripheral.identifier)
        peripheral.delegate = self
        equipment.connecting(id: peripheral.identifier.uuidString, name: peripheral.name, now: Self.clock)
        status = "Connecting to \(peripheral.name ?? "sensor")…"
        central.connect(peripheral)
    }

    /// Asks once per launch for the devices connected last time. The system knows them by
    /// identifier even when they aren't advertising yet; any it has forgotten are picked up
    /// when the scan finds them (`didDiscover`).
    private func restoreRememberedDevices() {
        guard !restoredRemembered, !remembered.isEmpty else { return }
        restoredRemembered = true
        let ids = remembered.compactMap(UUID.init(uuidString:))
        for peripheral in central.retrievePeripherals(withIdentifiers: ids) {
            awaitRemembered(peripheral)
        }
    }

    /// Links a remembered device whenever it turns up, without stopping the scan, so the
    /// rest of the devices still fill the list.
    private func awaitRemembered(_ peripheral: CBPeripheral) {
        let id = peripheral.identifier
        guard connectedPeripherals[id] == nil, awaitingRemembered[id] == nil else { return }
        awaitingRemembered[id] = peripheral
        if !peripherals.contains(where: { $0.identifier == id }) { peripherals.append(peripheral) }
        SessionLog.shared.info("ble", "Reconnecting \(peripheral.name ?? "sensor") from last session")
        central.connect(peripheral)
    }

    /// Clears every live sensor reading and its panel-visibility flag, leaving the
    /// workout and plan fields of the snapshot untouched. Used when a link drops so its
    /// panels disappear instead of showing the last value forever.
    private func resetTelemetry() {
        snapshot.hasPace = false
        snapshot.hasIncline = false
        snapshot.hasPower = false
        snapshot.hasCadence = false
        snapshot.hasHeartRate = false
        snapshot.hasDistance = false
        snapshot.speedMps = 0
        snapshot.inclinePercent = 0
        snapshot.powerWatts = 0
        snapshot.powerDisplayWatts = 0
        powerSmoother.reset()
        snapshot.cadenceRPM = 0
        snapshot.heartRateBPM = 0
        lastHeartRate = nil
        // A workout keeps its distance through a dropped link; otherwise it clears.
        snapshot.distanceMeters = distance.linkLost(workoutActive: snapshot.workoutActive)
        lastTelemetry = nil
        lastPaceSignal = nil
        lastPowerSignal = nil
        lastPulseSignal = nil
    }

    /// Updates the distance readout from one treadmill packet: the machine's total when
    /// the packet carries one, otherwise distance integrated from speed.
    private func trackDistance(machineMeters: Double?) {
        let reading = distance.track(
            now: Date().timeIntervalSinceReferenceDate,
            speedMps: snapshot.speedMps,
            machineMeters: machineMeters
        )
        snapshot.distanceMeters = reading.meters
        snapshot.distanceFromMachine = reading.fromMachine
        snapshot.hasDistance = true
    }

    /// Zeroes the workout's distance so it counts from now, from either source.
    private func resetWorkoutDistance() {
        distance.startWorkout()
        snapshot.distanceMeters = 0
    }

    func startWorkout(_ mode: WorkoutMode) {
        // A new workout starts with the trainer released: a run must never inherit a hold,
        // and a ride (or plan) engages ERG afresh on its own terms.
        releaseErg("ERG off")
        // A ride keeps the gears the rider was already in; anything else flattens the trainer.
        if mode != .biking { endGearing() }
        snapshot.workoutMode = mode
        snapshot.workoutActive = true
        KeepAwake.workoutRunning = true
        snapshot.workoutElapsed = 0
        snapshot.workoutEngineElapsed = 0
        snapshot.engineRunning = false
        // With no sensor to say the athlete has started, the clock waits for START.
        snapshot.manualClock = !movementSensorPresent(for: mode, at: Date())
        snapshot.manualRunning = false
        resetWorkoutDistance()
        landscapeTravel.reset()
        snapshot.workoutLandscapeMeters = 0
        plan = nil
        workoutFollowedPlan = false
        clearPlanReadout()
        let start = Date()
        workoutStartDate = start
        snapshot.workoutStartedAt = start
        workoutLastTick = start
        let workoutId = UUID().uuidString.lowercased()
        recording = WorkoutRecording(
            mode: mode,
            startedAt: start.timeIntervalSince1970,
            utcOffsetSeconds: Int32(TimeZone.current.secondsFromGMT(for: start)),
            workoutId: workoutId
        )
        recordingLastSample = nil
        equipment.startWorkout(workoutId: workoutId, mode: mode, now: Self.clock)
        #if PRO
        Usage.shared.workoutStarted()
        #endif
        SessionLog.shared.info("workout", "Started \(Self.label(mode)) (\(workoutId))")
        pendingPush = nil
        pushStatus = ""
        workoutTimer?.invalidate()
        workoutTimer = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.tickWorkout() }
        }
    }

    /// Starts the workout a plan describes. The plan's sport picks the mode, and an ERG
    /// plan asks for trainer control once, up front; if control is unavailable or refused
    /// the plan still runs as a target display. During a workout the plan takes over from
    /// here instead, replacing any plan already running, and the recording carries on.
    func startWorkout(plan: WorkoutPlan) {
        if snapshot.workoutActive {
            guard fits(plan) else { return }
            endPlan()
        } else {
            startWorkout(plan.sport() == .bike ? .biking : .running)
        }
        self.plan = plan
        plan.begin(engineSeconds: snapshot.workoutEngineElapsed, distanceMeters: snapshot.distanceMeters)
        workoutFollowedPlan = true
        // A test picked up partway keeps its result through a plan that isn't one.
        if let test = plan.ftpTest() { recording?.setFtpTest(test: test) }
        rampWatch = plan.ftpTest() == .ramp ? RampTestWatch() : nil
        chimedStep = nil
        snapshot.planSteps = plan.steps()
        ergManualOverride = nil
        planErg.resetOffset()
        ergOffsetWatts = 0
        SessionLog.shared.info("workout", "Following plan \"\(plan.name())\"")
        if plan.usesErg() { requestErgControl() }
    }

    /// Whether the running workout can take up `plan`: a ride takes a bike plan, a run a
    /// run plan, a mock swim neither. Anything fits with no workout running.
    func fits(_ plan: WorkoutPlan) -> Bool {
        guard snapshot.workoutActive else { return true }
        return snapshot.workoutMode == (plan.sport() == .bike ? .biking : .running)
    }

    /// Drops the plan and keeps the workout going as a free ride or run: the trainer is
    /// let go and the recording carries on.
    func endPlan() {
        guard let plan else { return }
        releaseErg("Free ride — ERG released")
        SessionLog.shared.info("workout", "Left plan \"\(plan.name())\"")
        self.plan = nil
        rampWatch = nil
        chimedStep = nil
        ergManualOverride = nil
        planErg.resetOffset()
        ergOffsetWatts = 0
        clearPlanReadout()
    }

    func stopWorkout() {
        #if PRO
        // What the workout used, for usage data, before the plan and its readout go.
        let usedPlan = workoutFollowedPlan
        let usedChime = usedPlan && stepSound
        let usedMode = snapshot.workoutMode
        let usedSeconds = snapshot.workoutElapsed
        #endif
        snapshot.workoutActive = false
        KeepAwake.workoutRunning = false
        snapshot.engineRunning = false
        snapshot.manualClock = false
        snapshot.manualRunning = false
        // Release the trainer before the plan goes away, while the link is still up.
        releaseErg("Workout stopped — ERG released")
        // The gears carry on with no workout: the next packet takes control and resends.
        simGrade = nil
        plan = nil
        rampWatch = nil
        ftpPrompt = nil
        ergManualOverride = nil
        planErg.resetOffset()
        ergOffsetWatts = 0
        clearPlanReadout()
        distance.endWorkout()
        equipment.endWorkout(now: Self.clock)
        if workoutStartDate != nil {
            SessionLog.shared.info("workout", String(
                format: "Stopped: %@ elapsed, %@ working",
                formatClock(seconds: Int64(snapshot.workoutElapsed)),
                formatClock(seconds: Int64(snapshot.workoutEngineElapsed))
            ))
        }
        workoutStartDate = nil
        snapshot.workoutStartedAt = nil
        workoutLastTick = nil
        workoutTimer?.invalidate()
        workoutTimer = nil
        links.workoutStopped()
        // Hand the finished recording to the push UI; an empty one is not worth offering,
        // nor one with no time on it (no sensor ever spoke), which Strava would refuse.
        if let recording, !recording.isEmpty(), recording.payload().elapsedTime > 0 {
            if let ftp = recording.ftpEstimate() {
                SessionLog.shared.info("workout", "FTP test: \(ftp.ftpWatts) W from \(Int(ftp.bestWatts.rounded())) W over \(ftp.windowSeconds) s")
                snapshot.ftpResult = ftp
            }
            pendingPush = recording
            pushStatus = "Ready to push"
            #if PRO
            if let usedMode {
                Usage.shared.workoutEnded(mode: usedMode, plan: usedPlan, stepChime: usedChime, seconds: usedSeconds)
            }
            #endif
        }
        recording = nil
        recordingLastSample = nil
    }

    func discardPendingPush() {
        pendingPush = nil
        pushStatus = ""
    }

    private static func label(_ mode: WorkoutMode) -> String {
        switch mode {
        case .running: return "run"
        case .biking: return "ride"
        case .mockSwim: return "mock swim"
        }
    }

    /// Whether something reports the signal that tells this mode's athlete is moving.
    private func movementSensorPresent(for mode: WorkoutMode, at now: Date) -> Bool {
        let last: Date?
        switch mode {
        case .running: last = lastPaceSignal
        case .biking: last = lastPowerSignal
        case .mockSwim: last = lastPulseSignal
        }
        guard let last else { return false }
        return now.timeIntervalSince(last) <= Self.movementSensorTimeout
    }

    /// The START/PAUSE key a workout with no movement sensor shows. The time since the last
    /// tick is banked under the old state first, so the press takes effect at once.
    func toggleManualClock() {
        guard snapshot.workoutActive, snapshot.manualClock else { return }
        let now = Date()
        if snapshot.engineRunning, let last = workoutLastTick {
            snapshot.workoutEngineElapsed += now.timeIntervalSince(last)
        }
        workoutLastTick = now
        snapshot.manualRunning.toggle()
        snapshot.engineRunning = snapshot.manualRunning
        SessionLog.shared.info("workout", snapshot.manualRunning ? "Manual clock started" : "Manual clock paused")
        updatePlan(at: now)
    }

    /// Engine time only advances while the athlete is working: telemetry has to be fresh
    /// *and* show movement — pace when running, power when biking. A mock swim has no
    /// movement sensor, so a live heart rate stands in: the clock runs while the strap
    /// reports and holds when it drops off or loses contact. A parked treadmill
    /// still streams packets, and a dropped sensor leaves the last value behind, so both
    /// staleness and zero have to be checked. With no such sensor at all, the athlete's
    /// START/PAUSE key is the whole answer; a sensor turning up takes over from it.
    private func engineIsRunning(at now: Date) -> Bool {
        guard let mode = snapshot.workoutMode else { return false }
        let manual = !movementSensorPresent(for: mode, at: now)
        if manual != snapshot.manualClock {
            snapshot.manualClock = manual
            // Either way the clock holds until the new source says go.
            snapshot.manualRunning = false
            SessionLog.shared.info("workout", manual ? "No movement sensor: clock is manual" : "Movement sensor found: clock follows it")
        }
        if manual { return snapshot.manualRunning }
        guard let last = lastTelemetry, now.timeIntervalSince(last) <= Self.telemetryTimeout else { return false }
        switch mode {
        case .running: return snapshot.hasPace && snapshot.speedMps > 0
        case .biking: return snapshot.hasPower && snapshot.powerWatts > 0
        case .mockSwim: return snapshot.hasHeartRate && snapshot.heartRateBPM > 0
        }
    }

    private func tickWorkout() {
        guard snapshot.workoutActive, let start = workoutStartDate else { return }
        let now = Date()
        snapshot.workoutElapsed = now.timeIntervalSince(start)
        let running = engineIsRunning(at: now)
        snapshot.engineRunning = running
        if running, let last = workoutLastTick {
            snapshot.workoutEngineElapsed += now.timeIntervalSince(last)
        }
        workoutLastTick = now
        giveUpOnExpiredLinks()
        updateLandscapeTravel(at: now)
        updatePlan(at: now)
        updateGearing()
        // The tick runs at 2 Hz for a smooth clock; the recording only needs 1 Hz.
        if recordingLastSample == nil || now.timeIntervalSince(recordingLastSample!) >= 1 {
            recording?.append(input: SampleInput(
                elapsedSeconds: snapshot.workoutElapsed,
                engineSeconds: snapshot.workoutEngineElapsed,
                distanceMeters: snapshot.distanceMeters,
                speedMps: snapshot.hasPace ? snapshot.speedMps : nil,
                powerWatts: snapshot.hasPower ? snapshot.powerWatts : nil,
                heartRateBpm: snapshot.hasHeartRate ? snapshot.heartRateBPM : nil,
                cadenceRpm: snapshot.hasCadence ? snapshot.cadenceRPM : nil,
                inclinePercent: snapshot.hasIncline ? snapshot.inclinePercent : nil,
                engineRunning: snapshot.engineRunning
            ))
            recordingLastSample = now
        }
    }

    /// A run moves the scenery by the workout's own distance. A ride moves it by power,
    /// but only while the engine runs, so a dropped power meter's last value does not
    /// keep the rider going.
    private func updateLandscapeTravel(at now: Date) {
        let running = snapshot.workoutMode == .running
        let biking = snapshot.workoutMode == .biking
        snapshot.workoutLandscapeMeters = landscapeTravel.update(input: TravelInput(
            now: now.timeIntervalSinceReferenceDate,
            distanceMeters: running ? snapshot.distanceMeters : nil,
            speedMps: running && snapshot.hasPace ? snapshot.speedMps : nil,
            powerWatts: biking && snapshot.engineRunning ? snapshot.powerWatts : nil
        )).meters
    }

    /// The plan cursor is a pure function of engine time, so a held engine parks the plan
    /// exactly where it parks the Engine pane — no separate clock to drift.
    private func updatePlan(at now: Date) {
        guard let plan else { return }
        let cursor = plan.cursor(engineSeconds: snapshot.workoutEngineElapsed, distanceMeters: snapshot.distanceMeters)
        snapshot.planActive = true
        snapshot.planName = plan.name()
        snapshot.planStepName = cursor.step.name ?? ""
        snapshot.planStepIndex = Int(cursor.stepIndex)
        snapshot.planStepCount = Int(cursor.stepCount)
        snapshot.planTarget = cursor.target
        snapshot.planNextTarget = cursor.nextTarget
        snapshot.planRemaining = cursor.remainingInStep
        snapshot.planRemainingMeters = cursor.remainingMeters
        snapshot.planStepFraction = cursor.fractionThroughStep
        snapshot.planFinished = cursor.finished
        snapshot.planHideClock = plan.hideClock()
        snapshot.planRemainingOverall = cursor.remainingInPlan
        snapshot.planOverallFraction = cursor.fractionThroughPlan
        let reached = cursor.finished ? Int(cursor.stepCount) : Int(cursor.stepIndex)
        if let chimedStep, reached != chimedStep, stepSound { NSSound(named: "Glass")?.play() }
        chimedStep = reached
        if let rampWatch,
           rampWatch.update(now: now.timeIntervalSinceReferenceDate, cursor: cursor, powerWatts: snapshot.hasPower ? snapshot.powerWatts : nil),
           let ftp = recording?.ftpEstimate() {
            SessionLog.shared.info("workout", "Ramp test over: \(ftp.ftpWatts) W FTP")
            snapshot.ftpResult = ftp
            ftpPrompt = ftp
        }
        apply(planErg.action(
            cursor: cursor,
            sport: plan.sport(),
            engineRunning: snapshot.engineRunning,
            manualOverride: ergManualOverride,
            now: now.timeIntervalSinceReferenceDate
        ))
    }

    /// Carries out what the plan decided. A Stop is skipped when there is nothing to write
    /// to — a dropped link has already cleared the control point, and reporting ERG state
    /// over a disconnect message is noise.
    private func apply(_ action: ErgAction) {
        switch action {
        case .noChange:
            break
        case let .setTarget(watts):
            ergEngaged = true
            setTargetPower(Int(watts))
        case let .release(reason):
            ergEngaged = false
            guard controlPoint != nil else { return }
            send(encodeStop())
            ergStatus = reason
        }
    }

    /// Lets go of the trainer whoever is holding it — the plan or a manual toggle.
    private func releaseErg(_ reason: String) {
        apply(planErg.release(reason: reason))
        if ergEngaged { stopErg(); ergStatus = reason }
    }

    private func clearPlanReadout() {
        snapshot.planActive = false
        snapshot.planName = ""
        snapshot.planStepName = ""
        snapshot.planStepIndex = 0
        snapshot.planStepCount = 0
        snapshot.planTarget = 0
        snapshot.planNextTarget = nil
        snapshot.planRemaining = 0
        snapshot.planRemainingMeters = nil
        snapshot.planStepFraction = 0
        snapshot.planFinished = false
        snapshot.planHideClock = false
        snapshot.planRemainingOverall = 0
        snapshot.planOverallFraction = 0
        snapshot.planSteps = []
    }

    /// Sends the finished workout to the webhook in `push.json`.
    func pushPendingWorkout() {
        guard let recording = pendingPush else { return }
        guard let config = PushConfig.load() else {
            pushStatus = WorkoutPushError.notConfigured.localizedDescription
            return
        }
        let payload = recording.payload()
        pushStatus = "Sending \(payload.samples.count) samples…"
        Task { @MainActor in
            do {
                pushStatus = try await WorkoutPushClient(config: config).send(payload)
                pendingPush = nil
            } catch {
                pushStatus = error.localizedDescription
                SessionLog.shared.error("push", "Push failed: \(error.localizedDescription)")
            }
        }
    }

    /// A packet the core rejects is dropped here; the core has already logged it with its
    /// bytes and the field that ran out.
    private func consume(_ bytes: [UInt8], characteristic: CBUUID, from device: UUID) {
        let packet = Data(bytes)
        let now = Self.clock
        let used = { (role: EquipmentRole) in self.equipment.reading(id: device.uuidString, role: role, now: now) }
        do {
            switch characteristic {
            case BLEUUID.treadmillData:
                let reading = try decodeTreadmillData(bytes: packet)
                lastTelemetry = Date()
                lastTreadmillData = lastTelemetry
                // Speed and incline keep their panels even when a packet leaves them out.
                snapshot.speedMps = reading.speedMps ?? 0; snapshot.hasPace = true
                lastPaceSignal = lastTelemetry
                snapshot.inclinePercent = reading.inclinePercent ?? 0; snapshot.hasIncline = true
                trackDistance(machineMeters: reading.distanceMeters)
                used(.speed); used(.incline)
                if reading.distanceMeters != nil { used(.distance) }
                if let watts = reading.powerWatts, watts != 0 { setPower(watts); used(.power) }
                if let bpm = reading.heartRateBpm, bpm != 0 { setHeartRate(bpm); used(.heartRate) }
            case BLEUUID.indoorBikeData:
                // Power, cadence and heart rate. Its speed is the bike's own estimate and
                // would show as running pace, so it's left out.
                let reading = try decodeIndoorBikeData(bytes: packet)
                lastTelemetry = Date()
                trainerSpeedMps = reading.speedMps
                // With no workout running nothing ticks, so each packet keeps the gears current.
                if !snapshot.workoutActive { updateGearing() }
                if let watts = reading.powerWatts { setPower(watts); used(.power) }
                if let rpm = reading.cadenceRpm { snapshot.cadenceRPM = rpm; snapshot.hasCadence = true; used(.cadence) }
                if let bpm = reading.heartRateBpm, bpm != 0 { setHeartRate(bpm); used(.heartRate) }
            case BLEUUID.runningMeasurement:
                // A footpod: pace and distance for a run on a treadmill that sends neither.
                let reading = try decodeRunningSpeedCadence(bytes: packet)
                lastTelemetry = Date()
                if reading.cadenceSpm != 0 { snapshot.cadenceRPM = reading.cadenceSpm; snapshot.hasCadence = true; used(.cadence) }
                // Two distance counters in one readout would fight, so the treadmill's wins.
                if let treadmill = lastTreadmillData, Date().timeIntervalSince(treadmill) < Self.telemetryTimeout {
                    if !loggedFootpodSkip {
                        loggedFootpodSkip = true
                        SessionLog.shared.info("ble", "Treadmill data present: footpod pace and distance ignored, cadence kept")
                    }
                    break
                }
                snapshot.speedMps = reading.speedMps; snapshot.hasPace = true
                lastPaceSignal = lastTelemetry
                trackDistance(machineMeters: reading.distanceMeters)
                used(.footpod)
            case BLEUUID.heartRateMeasurement:
                let reading = try decodeHeartRate(bytes: packet)
                lastTelemetry = Date()
                setHeartRate(reading.bpm)
                used(.heartRate)
            case BLEUUID.cyclingPowerMeasurement:
                let reading = try decodeCyclingPower(bytes: packet)
                lastTelemetry = Date()
                setPower(reading.powerWatts)
                used(.power)
            case BLEUUID.cyclingSpeedMeasurement:
                let reading = try decodeCyclingCadence(bytes: packet)
                lastTelemetry = Date()
                if let rpm = reading.cadenceRpm, rpm != 0 { snapshot.cadenceRPM = rpm; snapshot.hasCadence = true; used(.cadence) }
            default:
                return
            }
        } catch {
            return
        }
    }

    private func setPower(_ watts: Double) {
        snapshot.powerWatts = watts
        snapshot.hasPower = true
        lastPowerSignal = Date()
        powerSmoother.add(now: Self.clock, watts: watts)
        snapshot.powerDisplayWatts = powerSmoother.watts(now: Self.clock)
    }

    /// A strap without skin contact already decodes to 0 (`decode_heart_rate`).
    private func setHeartRate(_ bpm: Double) {
        snapshot.heartRateBPM = bpm
        snapshot.hasHeartRate = true
        lastHeartRate = Date()
        lastPulseSignal = lastHeartRate
    }

    /// Readings that stop arriving go to 0 rather than freezing on their last value: a
    /// strap taken off may simply go quiet, and the 3-second power average has to fall
    /// when a power meter does.
    private func refreshReadouts() {
        if snapshot.hasPower { snapshot.powerDisplayWatts = powerSmoother.watts(now: Self.clock) }
        if let last = lastHeartRate, Date().timeIntervalSince(last) > Self.telemetryTimeout {
            snapshot.heartRateBPM = 0
            lastHeartRate = nil
        }
    }

    /// One button-state message from a Zwift Ride. Everything else on that characteristic
    /// (battery, keep-alive) decodes to nothing and is ignored.
    private func consumeRideControls(_ bytes: [UInt8], from device: UUID) {
        guard let controls = decodeZwiftRide(bytes: Data(bytes)) else { return }
        equipment.reading(id: device.uuidString, role: .controls, now: Self.clock)
        let previous = ridePressed[device] ?? 0
        if controls.pressed != previous {
            if zwiftRideAutopilotPressed(previous: previous, pressed: controls.pressed) { rideAutopilotPresses += 1 }
            let shift = zwiftRideShift(previous: previous, pressed: controls.pressed, bothControllers: rideControllers.count >= 2)
            if shift != 0 { shiftGear(Int(shift)) }
            ridePressed[device] = controls.pressed
            SessionLog.shared.info("ble", String(format: "Zwift Ride buttons 0x%05X [%@]", controls.pressed, hex(bytes)))
        }
        rideSteer = zwiftRideSteer(controls: controls)
    }

    private func send(_ command: Data) {
        guard let peripheral = controlPeripheral, let controlPoint else {
            ergStatus = "Trainer control unavailable"
            return
        }
        peripheral.writeValue(command, for: controlPoint, type: .withResponse)
    }

    /// Asks the trainer for control. Does not mark ERG engaged: that only happens once a
    /// target is actually written, so the widget never shows a watt value nobody sent.
    func requestErgControl() {
        ergStatus = "Requesting control…"
        send(encodeRequestControl())
    }

    func setTargetPower(_ watts: Int) {
        ergStatus = "Setting target to \(watts) W…"
        ergTargetWatts = watts
        #if PRO
        if snapshot.workoutActive { Usage.shared.ergWritten() }
        #endif
        if let controlPeripheral { equipment.controlSent(id: controlPeripheral.identifier.uuidString, role: .erg, now: Self.clock) }
        send(encodeSetTargetPower(watts: Int32(clamping: watts)))
    }

    func stopErg() {
        ergStatus = "Stopping ERG…"
        ergEngaged = false
        send(encodeStop())
    }

    /// On/off for the ERG widget. With no plan driving the trainer this is direct manual
    /// control. With an ERG plan running, a tap instead sets `ergManualOverride`, so it
    /// pauses the plan's hold (even mid-step) or forces it on (even through a free-ride
    /// step) without the very next tick fighting back — see `PlanErgDriver.action`.
    /// ERG is for riding only — the widget is hidden outside a bike workout, and this
    /// guards the same rule.
    func toggleErgEngaged() {
        guard snapshot.workoutActive, snapshot.workoutMode == .biking else { return }
        guard let plan else {
            if ergEngaged {
                stopErg()
            } else {
                requestErgControl()
                ergEngaged = true
                setTargetPower(ergTargetWatts)
            }
            return
        }
        ergManualOverride = ergEngaged ? false : true
        if ergManualOverride == true { requestErgControl() }
        applyPlanErgNow(plan)
    }

    /// The plan's ERG decision straight away, rather than on the next tick.
    private func applyPlanErgNow(_ plan: WorkoutPlan) {
        let cursor = plan.cursor(engineSeconds: snapshot.workoutEngineElapsed, distanceMeters: snapshot.distanceMeters)
        apply(planErg.action(
            cursor: cursor,
            sport: plan.sport(),
            engineRunning: snapshot.engineRunning,
            manualOverride: ergManualOverride,
            now: Date().timeIntervalSinceReferenceDate
        ))
    }

    // MARK: Virtual gearing

    /// Trainer control and ERG off, on a ride or with no workout running: the gears drive
    /// the trainer instead.
    var gearingActive: Bool {
        (!snapshot.workoutActive || snapshot.workoutMode == .biking) && ergAvailable && controlPoint != nil && !ergEngaged
    }

    /// Up (+1, harder) or down (−1, easier) a gear, from the Zwift Ride, the keyboard or
    /// the ERG panel.
    func shiftGear(_ delta: Int) {
        guard gearingActive else { return }
        let next = min(max(gear + delta, 1), Int(virtualGearCount()))
        guard next != gear else { return }
        gear = next
        updateGearing(force: true)
    }

    /// Keeps the trainer on the grade the gear needs at its current wheel speed: sent at
    /// once on a shift, otherwise when it has moved by 0.1 % and at most once a second.
    private func updateGearing(force: Bool = false) {
        guard gearingActive else {
            // ERG took over (or the ride ended); it writes its own commands.
            simGrade = nil
            return
        }
        let speed = trainerSpeedMps ?? virtualSpeedMps(powerWatts: snapshot.hasPower ? snapshot.powerWatts : 0)
        let grade = virtualGearGrade(gear: UInt8(gear), trainerSpeedMps: speed)
        let now = Date()
        if let simGrade, !force, abs(grade - simGrade) < 0.1 || now.timeIntervalSince(simSentAt) < 1 { return }
        if simGrade == nil {
            send(encodeRequestControl())
            SessionLog.shared.info("erg", "Virtual gearing on, gear \(gear)")
        }
        #if PRO
        Usage.shared.gearingWritten()
        #endif
        if let controlPeripheral { equipment.controlSent(id: controlPeripheral.identifier.uuidString, role: .gearing, now: Self.clock) }
        send(encodeSetSimulation(gradePercent: grade))
        simGrade = grade
        simSentAt = now
    }

    /// Leaves the trainer on a flat road when gearing gives way to a run.
    private func endGearing() {
        guard simGrade != nil else { return }
        if controlPoint != nil { send(encodeSetSimulation(gradePercent: 0)) }
        simGrade = nil
    }

    /// The ERG panel's −/+. With no plan it moves the target itself; with a plan holding
    /// the trainer it moves every target of the plan by that much, from now on.
    func adjustErgTarget(by delta: Int) {
        guard ergEngaged else { return }
        guard let plan else {
            setTargetPower(max(ergTargetWatts + delta, 0))
            return
        }
        ergOffsetWatts = Int(planErg.adjustOffset(delta: Int32(delta)))
        applyPlanErgNow(plan)
    }

    fileprivate func markControlPoint(_ characteristic: CBCharacteristic, on peripheral: CBPeripheral, machineData: Set<CBUUID>) {
        // TrainPane controls bike trainers only. Treadmills (and rowers, cross trainers and
        // climbers) expose the same FTMS control point, and a Stop on one would halt the
        // belt, so a machine that reports any of those data types is never controlled,
        // whoever made it. Their readings are still shown.
        let notBikes = ["2ACD", "2ACE", "2ACF", "2AD0", "2AD1"].map { CBUUID(string: $0) }
        guard machineData.isDisjoint(with: notBikes),
              peripheral.name?.localizedCaseInsensitiveContains("kickr run") != true else {
            SessionLog.shared.info("erg", "\(peripheral.name ?? "Machine") isn't a bike trainer: not taking control")
            return
        }
        guard characteristic.properties.contains(.write) || characteristic.properties.contains(.writeWithoutResponse) else { return }
        controlPoint = characteristic
        controlPeripheral = peripheral
        ergAvailable = true
        ergStatus = "Trainer control available — request control to start"
        // Back after a drop mid-ride: take control again. An ERG plan writes its target on
        // the next tick; manual ERG goes back to the watts it held. Gears resend on their own.
        guard snapshot.workoutActive, snapshot.workoutMode == .biking else { return }
        if plan?.usesErg() == true {
            requestErgControl()
        } else if links.takeResumeManualErg() {
            requestErgControl()
            ergEngaged = true
            setTargetPower(ergTargetWatts)
        }
    }

    fileprivate func handleControlResponse(_ bytes: [UInt8], from device: UUID) {
        let response = decodeControlResponse(bytes: Data(bytes))
        if case .success = response {
            equipment.controlResponse(id: device.uuidString, accepted: true, now: Self.clock)
        } else {
            equipment.controlResponse(id: device.uuidString, accepted: false, now: Self.clock)
        }
        switch response {
        case .success: ergStatus = "Trainer accepted command"
        case .notSupported: ergStatus = "Command not supported"
        case .invalidParameter: ergStatus = "Invalid parameter"
        case .operationFailed: ergStatus = "Operation failed"
        case .controlNotPermitted: ergStatus = "Control not permitted — request control first"
        case let .unexpected(code):
            ergStatus = "Unexpected trainer response (\(code))"
            SessionLog.shared.warn("erg", "Control point indication [\(hex(bytes))]")
        }
    }

}

extension SensorStore: CBCentralManagerDelegate {
    nonisolated func centralManagerDidUpdateState(_ central: CBCentralManager) {
        Task { @MainActor in
            self.status = central.state == .poweredOn ? "Ready" : "Bluetooth unavailable (\(central.state.rawValue))"
            if central.state == .poweredOn {
                self.scan()
                self.restoreRememberedDevices()
            }
        }
    }

    nonisolated func centralManager(_ central: CBCentralManager, didDiscover peripheral: CBPeripheral,
                                    advertisementData: [String: Any], rssi RSSI: NSNumber) {
        let accepted = DeviceFilter.accepts(peripheral, advertisementData: advertisementData)
        Task { @MainActor in
            // A device connected last session is always listed, and linked once it shows.
            let isRemembered = self.remembered.contains(peripheral.identifier.uuidString)
            guard accepted || isRemembered else { return }
            if isRemembered { self.awaitRemembered(peripheral) }
            guard !self.peripherals.contains(where: { $0.identifier == peripheral.identifier }) else { return }
            self.peripherals.append(peripheral)
            SessionLog.shared.info("ble", "Found \(peripheral.name ?? "unnamed") (\(peripheral.identifier.uuidString.prefix(8)), RSSI \(RSSI))")
        }
    }

    nonisolated func centralManager(_ central: CBCentralManager, didConnect peripheral: CBPeripheral) {
        Task { @MainActor in
            // A remembered device has turned up: it becomes ours from here on.
            if self.awaitingRemembered.removeValue(forKey: peripheral.identifier) != nil {
                self.connectedPeripherals[peripheral.identifier] = peripheral
                self.connectedIDs.insert(peripheral.identifier)
                peripheral.delegate = self
                self.equipment.connecting(id: peripheral.identifier.uuidString, name: peripheral.name, now: Self.clock)
            }
            self.status = "Connected: \(peripheral.name ?? "sensor")"
            if let away = self.links.linkUp(id: peripheral.identifier.uuidString, now: Self.clock) {
                SessionLog.shared.info("ble", "Reconnected \(peripheral.name ?? "sensor") after \(Int(away)) s")
                self.status = "Reconnected: \(peripheral.name ?? "sensor")"
            }
            self.equipment.connected(id: peripheral.identifier.uuidString, name: peripheral.name, now: Self.clock)
            peripheral.discoverServices([
                BLEUUID.deviceInformation,
                BLEUUID.treadmillService,
                BLEUUID.runningService,
                BLEUUID.cyclingPowerService,
                BLEUUID.cyclingSpeedService,
                BLEUUID.heartRateService,
                BLEUUID.zwiftRideService,
                BLEUUID.zwiftService,
            ])
        }
    }

    nonisolated func centralManager(_ central: CBCentralManager, didFailToConnect peripheral: CBPeripheral, error: Error?) {
        Task { @MainActor in
            // A remembered device that won't link is left for the athlete to connect by hand.
            if self.awaitingRemembered.removeValue(forKey: peripheral.identifier) != nil {
                SessionLog.shared.warn("ble", "\(peripheral.name ?? "sensor") from last session failed to connect: \(error?.localizedDescription ?? "unknown error")")
                return
            }
            self.equipment.connectFailed(id: peripheral.identifier.uuidString)
            // Still within the wait for a dropped device: try again shortly.
            if let retry = self.links.connectFailed(id: peripheral.identifier.uuidString, now: Self.clock) {
                DispatchQueue.main.asyncAfter(deadline: .now() + retry) {
                    MainActor.assumeIsolated {
                        guard self.links.isWaiting(id: peripheral.identifier.uuidString) else { return }
                        self.central.connect(peripheral)
                    }
                }
                return
            }
            self.clearPeripheralConnection(peripheral, status: "Connection failed: \(error?.localizedDescription ?? "Unknown error")")
        }
    }

    nonisolated func centralManager(_ central: CBCentralManager, didDisconnectPeripheral peripheral: CBPeripheral, error: Error?) {
        Task { @MainActor in
            if let error {
                SessionLog.shared.warn("ble", "\(peripheral.name ?? "sensor") dropped: \(error.localizedDescription)")
            }
            self.clearPeripheralConnection(peripheral, status: "Disconnected", dropped: error != nil)
        }
    }
}

extension SensorStore: CBPeripheralDelegate {
    nonisolated func peripheral(_ peripheral: CBPeripheral, didDiscoverServices error: Error?) {
        if let error {
            SessionLog.shared.warn("ble", "\(peripheral.name ?? "sensor") service discovery failed: \(error.localizedDescription)")
        }
        let found = peripheral.services?.map(\.uuid.uuidString) ?? []
        let id = peripheral.identifier
        Task { @MainActor in self.equipment.services(id: id.uuidString, uuids: found) }
        peripheral.services?.forEach { service in
            let wanted: [CBUUID]
            switch service.uuid {
            // The Fitness Machine Service: treadmills send Treadmill Data, trainers and
            // spin bikes Indoor Bike Data.
            case BLEUUID.treadmillService: wanted = [BLEUUID.treadmillData, BLEUUID.indoorBikeData, BLEUUID.fitnessMachineControlPoint]
            case BLEUUID.runningService: wanted = [BLEUUID.runningMeasurement]
            case BLEUUID.cyclingPowerService: wanted = [BLEUUID.cyclingPowerMeasurement]
            case BLEUUID.cyclingSpeedService: wanted = [BLEUUID.cyclingSpeedMeasurement]
            case BLEUUID.heartRateService: wanted = [BLEUUID.heartRateMeasurement]
            case BLEUUID.zwiftRideService, BLEUUID.zwiftService:
                wanted = [BLEUUID.zwiftAsync, BLEUUID.zwiftSyncRx, BLEUUID.zwiftSyncTx]
            case BLEUUID.deviceInformation: wanted = Array(BLEUUID.deviceInfoFields.keys)
            default: wanted = []
            }
            peripheral.discoverCharacteristics(wanted, for: service)
        }
    }

    nonisolated func peripheral(_ peripheral: CBPeripheral, didDiscoverCharacteristicsFor service: CBService, error: Error?) {
        service.characteristics?.forEach { characteristic in
            if BLEUUID.deviceInfoFields[characteristic.uuid] != nil, characteristic.properties.contains(.read) {
                peripheral.readValue(for: characteristic)
                return
            }
            if characteristic.properties.contains(.notify) || characteristic.properties.contains(.indicate) {
                peripheral.setNotifyValue(true, for: characteristic)
                SessionLog.shared.info("ble", "\(peripheral.name ?? "sensor"): subscribed to \(characteristic.uuid.uuidString)")
            }
            if characteristic.uuid == BLEUUID.fitnessMachineControlPoint {
                // What kind of machine this is shows in which data characteristic it has.
                let machineData = Set(service.characteristics?.map(\.uuid) ?? [])
                Task { @MainActor in self.markControlPoint(characteristic, on: peripheral, machineData: machineData) }
            }
            // A Zwift controller stays silent until it is greeted with `RideOn`. The writes
            // queue behind the subscriptions above, so no button message is missed.
            if characteristic.uuid == BLEUUID.zwiftAsync {
                let id = peripheral.identifier
                Task { @MainActor in self.rideControllers.insert(id) }
            }
            if characteristic.uuid == BLEUUID.zwiftSyncRx {
                let type: CBCharacteristicWriteType = characteristic.properties.contains(.writeWithoutResponse) ? .withoutResponse : .withResponse
                peripheral.writeValue(zwiftRideHandshake(), for: characteristic, type: type)
                SessionLog.shared.info("ble", "\(peripheral.name ?? "controller"): sent RideOn")
            }
        }
    }

    nonisolated func peripheral(_ peripheral: CBPeripheral, didUpdateValueFor characteristic: CBCharacteristic, error: Error?) {
        if let error {
            SessionLog.shared.warn("ble", "\(characteristic.uuid.uuidString) update failed: \(error.localizedDescription)")
        }
        guard let data = characteristic.value else { return }
        let bytes = Array(data)
        let uuid = characteristic.uuid
        let device = peripheral.identifier
        let name = peripheral.name ?? "sensor"
        Task { @MainActor in
            if let field = BLEUUID.deviceInfoFields[uuid] {
                self.equipment.deviceInfo(id: device.uuidString, field: field, value: data)
                SessionLog.shared.info("ble", "\(name): \(field) \"\(String(decoding: data, as: UTF8.self).trimmingCharacters(in: .controlCharacters))\"")
            } else if uuid == BLEUUID.fitnessMachineControlPoint {
                self.handleControlResponse(bytes, from: device)
            } else if uuid == BLEUUID.zwiftAsync {
                self.consumeRideControls(bytes, from: device)
            } else {
                self.consume(bytes, characteristic: uuid, from: device)
            }
        }
    }
}

extension SensorStore {
    /// `Wahoo Fitness · KICKR CORE · fw 4.2.1`, from the Device Information service.
    func deviceDetail(_ id: UUID) -> String? {
        guard let info = equipment.device(id: id.uuidString) else { return nil }
        let parts = [info.manufacturer, info.model, info.firmware.map { "fw \($0)" }].compactMap { $0 }
        return parts.isEmpty ? nil : parts.joined(separator: " · ")
    }

    /// The clock equipment reports count on.
    static var clock: Double { Date().timeIntervalSinceReferenceDate }

    /// The report for the workout that just ended, or nil when sharing is off or the
    /// workout used no device.
    func equipmentReport(verdicts: [EquipmentVerdict]) -> String? {
        guard shareEquipmentReports else { return nil }
        let info = Bundle.main.infoDictionary
        let v = ProcessInfo.processInfo.operatingSystemVersion
        return equipment.reportJson(verdicts: verdicts, context: EquipmentContext(
            appVersion: info?["CFBundleShortVersionString"] as? String ?? "dev",
            os: "macOS \(v.majorVersion).\(v.minorVersion).\(v.patchVersion)",
            bluetoothAdapter: nil
        ))
    }

    /// Discovered peripherals with how each relates to this app: ours first, then ones
    /// another app holds, then the rest, each group by name.
    var listedDevices: [(peripheral: CBPeripheral, link: DeviceLink)] {
        peripherals.map { peripheral -> (CBPeripheral, DeviceLink) in
            if connectedIDs.contains(peripheral.identifier) {
                return (peripheral, .mine)
            }
            if systemConnectedIDs.contains(peripheral.identifier) {
                return (peripheral, .heldByOther)
            }
            return (peripheral, .available)
        }
        .sorted { lhs, rhs in
            func rank(_ link: DeviceLink) -> Int {
                switch link {
                case .mine: return 0
                case .heldByOther: return 1
                case .available: return 2
                }
            }
            let (l, r) = (rank(lhs.1), rank(rhs.1))
            if l != r { return l < r }
            return (lhs.0.name ?? "") < (rhs.0.name ?? "")
        }
    }

    /// Full names of the devices this app is connected to, for feedback emails.
    var connectedDeviceNames: [String] {
        listedDevices.filter { $0.link == .mine }.map { $0.peripheral.name ?? "Unnamed device" }
    }
}
