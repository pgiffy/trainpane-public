import SwiftUI
import CoreBluetooth
import Network
import AppKit
import UniformTypeIdentifiers
import WebKit

struct ContentView: View {
    @StateObject private var sensors = SensorStore()
    @StateObject private var layout = LayoutStore()
    @State private var transparent = false
    #if PRO
    @StateObject private var extras = ExtrasStore()
    @StateObject private var raceCountdown = RaceCountdownStore()
    @StateObject private var webPage = WebPageStore()
    @StateObject private var landscape = LandscapeStore()
    @StateObject private var territory = TerritoryStore()
    @StateObject private var account = AccountStore()
    private static let usageMinute = Timer.publish(every: 60, on: .main, in: .common).autoconnect()

    private static func usagePanel(_ id: ExtraPanelID) -> UsagePanel {
        switch id {
        case .landscape: return .landscape
        case .territory: return .territory
        case .webPage: return .webPage
        case .whiteboard: return .whiteboard
        case .countdown: return .countdown
        case .stopwatch: return .stopwatch
        }
    }
    #endif
    @AppStorage("distanceUnitKm") private var distanceKm = false
    /// True while the Plan pane's SHOW key is held, for a plan that hides its clock.
    @State private var peekingClock = false
    /// The setup version last finished; below `Onboarding.version`, the setup sheet shows.
    @AppStorage(Onboarding.completedKey) private var onboardedVersion = 0
    @AppStorage(DeviceFilter.showAllKey) private var showAllDevices = false
    /// What a `.zwo` plan's percentages are of; filled in by FTP tests, editable in the
    /// Workout popover.
    @AppStorage(PlanLibrary.ftpKey) private var ftpWatts = 0

    /// On-screen frames of every expanded movable panel (telemetry + extras), reported via
    /// `PanelFrameKey`, handed to the pass-through view so overlay-mode hit testing knows
    /// exactly where the interactive boxes are.
    @State private var panelFrames: [CGRect] = []

    @State private var showDevices = false
    @State private var showWorkout = false
    @State private var showStop = false
    @State private var showPush = false
    @State private var showRemoved = false
    /// A minimized chip being dragged while customizing, and where it is (canvas points).
    @State private var chipDrag: (id: PanelID, location: CGPoint)? = nil
    /// The panel canvas's size, for placing and saving chip positions.
    @State private var canvasSize: CGSize = .zero
    /// Plan files listed when the Workout popover opens, and the last load failure.
    @State private var planFiles: [URL] = []
    @State private var planError = ""
    /// The note for each finished workout's activity, by workout id: the only description
    /// it gets. Keyed so the next workout starts empty.
    @State private var pushNotes: [String: String] = [:]
    #if PRO
    @State private var showExtras = false
    @State private var showAccount = false
    /// The athlete's word on each device the finished workout used, by device id, and the
    /// note under a ✕.
    @State private var equipmentVerdicts: [String: Bool] = [:]
    @State private var equipmentNotes: [String: String] = [:]
    #endif

    private var ergReadout: ErgReadout {
        ErgReadout(
            available: sensors.ergAvailable,
            engaged: sensors.ergEngaged,
            targetWatts: sensors.ergTargetWatts,
            manual: sensors.plan == nil,
            offset: sensors.ergOffsetWatts,
            onToggle: { sensors.toggleErgEngaged() },
            onAdjust: { sensors.adjustErgTarget(by: $0) },
            gear: sensors.gearingActive ? sensors.gear : nil,
            onShift: { sensors.shiftGear($0) }
        )
    }

    private var visiblePanels: [(id: PanelID, content: PanelContent)] {
        let erg = ergReadout
        let units = DistanceUnits(km: distanceKm, setKm: { distanceKm = $0 })
        let sound = StepSound(on: sensors.stepSound, toggle: { sensors.stepSound.toggle() })
        let peek = ClockPeek(held: peekingClock, hold: { peekingClock = $0 })
        let clock = ManualClock(toggle: { sensors.toggleManualClock() })
        return PanelID.allCases.compactMap { id in
            panelContent(id, sensors.snapshot, erg: erg, units: units, sound: sound, peek: peek, clock: clock).map { (id, $0) }
        }
    }

    var body: some View {
            // The canvas is the whole window in both modes, with the toolbar floating over
            // it, so every panel position is identical in and out of overlay mode.
            panelCanvas
            .padding(18)
            .frame(minWidth: 880, minHeight: 640)
            .background {
                if !transparent { CRTBackground().ignoresSafeArea() }
            }
            .overlay(alignment: .topTrailing) {
                if transparent {
                    ChromeButton(
                        title: "Exit overlay",
                        glyph: "▣",
                        tint: Theme.cyan
                    ) { transparent = false }
                        // Reported like a panel, so the whole key takes clicks in
                        // pass-through mode, its shadow and hover offset included.
                        .background(GeometryReader { geo in
                            Color.clear.preference(key: PanelFrameKey.self, value: [geo.frame(in: .global).insetBy(dx: -6, dy: -6)])
                        })
                        .padding(12)
                }
            }
            .overlay {
                // Second way out, and the one key the app keeps: Escape, for when the
                // pointer is passing through and there is nothing left to click.
                if transparent {
                    Button("Exit overlay") { transparent = false }
                        .keyboardShortcut(.escape, modifiers: [])
                        .opacity(0)
                        .frame(width: 0, height: 0)
                        .accessibilityHidden(true)
                }
            }
        .preferredColorScheme(.dark)
        .onPreferenceChange(PanelFrameKey.self) { panelFrames = $0 }
        .sheet(isPresented: Binding(get: { onboardedVersion < Onboarding.version }, set: { _ in })) {
            onboarding
            // Only "Start training" closes it, so the safety step can't be skipped.
            .interactiveDismissDisabled()
        }
        .sheet(isPresented: Binding(get: { sensors.ftpPrompt != nil }, set: { if !$0 { sensors.ftpPrompt = nil } })) {
            if let ftp = sensors.ftpPrompt {
                FtpResultView(ftp: ftp, stop: { sensors.stopWorkout() }, keepRiding: { sensors.ftpPrompt = nil })
            }
        }
        // A finished FTP test is the best FTP there is for .zwo plans.
        .onChange(of: sensors.snapshot.ftpResult?.ftpWatts) { if let watts = $0 { ftpWatts = Int(watts) } }
        .onChange(of: sensors.pendingPush != nil) { finished in
            // A workout just ended: ask right away whether to push or trash it. The Push
            // key lives in the toolbar, which the overlay hides.
            guard finished else { return }
            #if PRO
            // An FTP test's result goes on the account straight away, push or trash.
            if account.state == .signedIn, let ftp = sensors.pendingPush?.ftpEstimate() { account.saveFtp(ftp) }
            #endif
            transparent = false
            // Next turn of the run loop, so the popover anchors to the key once it exists.
            DispatchQueue.main.async { showPush = true }
        }
        #if PRO
        .onReceive(Self.usageMinute) { _ in
            for id in extras.visible { Usage.shared.panelOpen(Self.usagePanel(id), seconds: 60) }
        }
        .onChange(of: transparent) { Usage.shared.overlay($0) }
        // SHOW can vanish under a held pointer (the plan ends or is switched), and then its
        // release never arrives: start every plan state change hidden again.
        .onChange(of: sensors.snapshot.planActive && !sensors.snapshot.planFinished) { _ in peekingClock = false }
        .onChange(of: askingForSupport) { if $0 { transparent = false } }
        // Signed in on a new computer: the account's last FTP test, until one is set here.
        .onChange(of: account.user?.ftp?.watts) { if ftpWatts == 0, let watts = $0 { ftpWatts = watts } }
        // Back from the account page after subscribing: check straight away, so the ask
        // doesn't come back for a supporter.
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            if account.trialOverUnpaid { account.refreshSupport() }
        }
        #endif
        .onAppear {
            AppDelegate.store = sensors
            AppDelegate.confirmQuit = confirmQuit
            #if PRO
            Usage.shared.start()
            AppDelegate.account = account
            // Not over the setup sheet; a crash from before it is offered next launch.
            if onboardedVersion >= Onboarding.version {
                DispatchQueue.main.asyncAfter(deadline: .now() + 1) { CrashReporter.checkAtLaunch(account: account) }
            }
            // Waits for itself until the setup sheet, a crash report or a workout is done.
            Updates.checkAtLaunch()
            #endif
        }
        .background(WindowAccessor(transparent: transparent, panelFrames: panelFrames) { transparent = false })
    }

    private var onboarding: some View {
        #if PRO
        OnboardingView(sensors: sensors, account: account, distanceKm: $distanceKm) {
            onboardedVersion = Onboarding.version
        }
        #else
        OnboardingView(sensors: sensors, distanceKm: $distanceKm) {
            onboardedVersion = Onboarding.version
        }
        #endif
    }

    private var statusColor: Color {
        let text = sensors.status.lowercased()
        if text.contains("unavailable") || text.contains("failed") { return Color(hex: 0xFF4B4B) }
        if text.hasPrefix("connected") { return Theme.lime }
        if text.contains("connecting") || text.contains("scanning") { return Theme.amber }
        return Theme.cyan
    }
    private var statusPill: some View {
        HStack(spacing: 7) {
            Rectangle()
                .fill(statusColor)
                .frame(width: 8, height: 8)
                .phosphor(statusColor, radius: 5)
            Text(sensors.status.uppercased())
                .font(Theme.pixel(10, .heavy)).kerning(1.2)
                .foregroundStyle(Theme.ink)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .pixelBox(fill: Color.black.opacity(0.45), border: statusColor, bevel: false)
    }

    /// Popovers open away from the canvas edge the toolbar sits against.
    private var popoverEdge: Edge {
        let toolbar = layout.toolbar
        if toolbar.vertical { return toolbar.x > 0.5 ? .leading : .trailing }
        return toolbar.y > 0.5 ? .top : .bottom
    }

    /// The toolbar's keys, laid out by `MovableToolbar` as a row or a column.
    @ViewBuilder private func controls(vertical: Bool) -> some View {
        if !askingForSupport { trainingControls(vertical: vertical) }
        if sensors.pendingPush != nil {
            ChromeButton(title: "Push ▾", glyph: "⇪", tint: Color(hex: 0xFF8A3D)) { showPush = true }
                .popover(isPresented: $showPush, arrowEdge: popoverEdge) { pushPopover }
        }
        ToolbarDivider(vertical: vertical)
        accountControls
    }

    /// Everything that trains: hidden while the trial or subscription has lapsed.
    @ViewBuilder private func trainingControls(vertical: Bool) -> some View {
        if sensors.snapshot.workoutActive {
            ChromeButton(title: "Stop ▾", glyph: "■", tint: Color(hex: 0xFF4B4B)) {
                planFiles = PlanLibrary.list(zwo: true)
                planError = ""
                showStop = true
            }
                .popover(isPresented: $showStop, arrowEdge: popoverEdge) { stopPopover }
        } else {
            ChromeButton(title: "Workout ▾", glyph: "▷", tint: Theme.lime) {
                planFiles = PlanLibrary.list(zwo: true)
                planError = ""
                showWorkout = true
            }
                .popover(isPresented: $showWorkout, arrowEdge: popoverEdge) { workoutPopover }
        }
        ChromeButton(
            title: deviceKeyTitle,
            glyph: "◎",
            tint: sensors.connectedIDs.isEmpty ? Theme.cyan : Theme.lime
        ) {
            showDevices = true
        }
        .popover(isPresented: $showDevices, arrowEdge: popoverEdge) { devicePopover }
        ChromeButton(title: "Customize", glyph: "▦", tint: layout.customizing ? Theme.magenta : nil) {
            layout.customizing.toggle()
        }
        if layout.customizing {
            ChromeButton(title: "Reset", glyph: "↺") { layout.reset() }
        }
        if !layout.removed.isEmpty {
            ChromeButton(title: "Removed ▾", glyph: "⊟", tint: Theme.magenta) { showRemoved = true }
                .popover(isPresented: $showRemoved, arrowEdge: popoverEdge) { removedPopover }
        }
        #if PRO
        ChromeButton(
            title: "Extras ▾",
            glyph: "✎",
            tint: extras.visible.isEmpty ? nil : Theme.violet
        ) {
            showExtras = true
        }
        .popover(isPresented: $showExtras, arrowEdge: popoverEdge) { extrasPopover }
        #endif
        ChromeButton(title: "Overlay", glyph: "▨", tint: Theme.cyan) { transparent = true }
    }

    /// The account, feedback, log and quit: always there, even under the support ask.
    @ViewBuilder private var accountControls: some View {
        #if PRO
        ChromeButton(title: accountKeyTitle, glyph: "◉", tint: account.state == .signedIn ? Theme.lime : nil) {
            showAccount = true
        }
        .popover(isPresented: $showAccount, arrowEdge: popoverEdge) { accountPopover }
        ChromeButton(title: "Feedback", glyph: "✉") { Feedback.compose(devices: sensors.connectedDeviceNames) }
        #endif
        ChromeButton(title: "Log", glyph: "≡") { exportLog() }
        ChromeButton(
            title: "Quit",
            glyph: "✕",
            tint: Color(hex: 0xFF4B4B)
        ) {
            // Full teardown — ERG stop, BLE link, timers — runs in
            // applicationShouldTerminate. The saved layout is deliberately kept.
            NSApplication.shared.terminate(nil)
        }
    }

    /// The trial is over without a subscription and the ask hasn't been closed this week:
    /// `supportAsk` covers the panels until Not now. Never in the middle of a workout.
    private var askingForSupport: Bool {
        #if PRO
        return account.shouldAskForSupport && !sensors.snapshot.workoutActive
        #else
        return false
        #endif
    }

    /// The finished workout still waiting to leave the app: not yet sent to TrainPane when
    /// signed in, not yet sent to the webhook otherwise (a sent one is cleared).
    private var hasUnpushedWorkout: Bool {
        guard let recording = sensors.pendingPush else { return false }
        #if PRO
        guard account.state == .signedIn else { return true }
        return account.job?.workoutId != recording.payload().workoutId
        #else
        _ = recording
        return true
        #endif
    }

    /// Every quit route asks here first. A running workout or an unpushed one gets a
    /// choice: push it (which cancels the quit and opens the Push popover, stopping the
    /// workout first if it is still running), quit anyway, or cancel.
    private func confirmQuit() -> Bool {
        let running = sensors.snapshot.workoutActive
        guard running || hasUnpushedWorkout else { return true }
        let alert = NSAlert()
        alert.alertStyle = .warning
        if running {
            alert.messageText = "A workout is still running"
            alert.informativeText = "Stop it and push it before quitting? Quitting now discards it."
            alert.addButton(withTitle: "Stop & Push…")
        } else {
            alert.messageText = "This workout hasn't been pushed"
            alert.informativeText = "Push it before quitting? Quitting now discards it."
            alert.addButton(withTitle: "Push…")
        }
        alert.addButton(withTitle: "Quit Without Pushing")
        alert.addButton(withTitle: "Cancel")
        switch alert.runModal() {
        case .alertFirstButtonReturn:
            if running { sensors.stopWorkout() }
            // The Push key lives in the toolbar, which the overlay hides.
            transparent = false
            if sensors.pendingPush != nil {
                // After the alert has gone, so the popover anchors to a settled window.
                DispatchQueue.main.async { showPush = true }
            }
            return false
        case .alertSecondButtonReturn:
            SessionLog.shared.info("app", running ? "Quit during a workout without pushing it" : "Quit without pushing the finished workout")
            return true
        default:
            return false
        }
    }

    #if PRO
    private func confirmDeleteAccount() {
        let alert = NSAlert()
        alert.alertStyle = .critical
        alert.messageText = "Delete your TrainPane account?"
        alert.informativeText = "This disconnects Strava and deletes every workout TrainPane holds. Activities already on Strava stay there. This can't be undone."
        alert.addButton(withTitle: "Delete Account")
        alert.addButton(withTitle: "Cancel")
        alert.buttons[0].hasDestructiveAction = true
        if alert.runModal() == .alertFirstButtonReturn { account.deleteAccount() }
    }

    private var accountKeyTitle: String {
        guard account.state == .signedIn else { return "Account" }
        let name = account.email.split(separator: "@").first.map(String.init) ?? ""
        return name.isEmpty ? "Account" : "Account · \(name)"
    }

    /// Sign-in and the Strava connection for the TrainPane account.
    private var accountPopover: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("TRAINPANE ACCOUNT").font(Theme.pixel(10, .black)).kerning(2).foregroundStyle(Theme.lime)
            switch account.state {
            case .notConfigured:
                Text("NO TRAINPANE SERVER CONFIGURED — WRITE ~/.config/trainpane/account.json")
                    .font(Theme.pixel(9, .heavy)).kerning(1).foregroundStyle(Theme.inkFaint)
                    .fixedSize(horizontal: false, vertical: true)
            case .signedOut:
                Text("SIGN IN WITH EMAIL OR GOOGLE TO UPLOAD WORKOUTS TO STRAVA")
                    .font(Theme.pixel(9, .heavy)).kerning(1).foregroundStyle(Theme.inkMuted)
                    .fixedSize(horizontal: false, vertical: true)
                ChromeButton(title: "Sign in", glyph: "⎆", tint: Theme.lime) { account.signIn() }
            case .signedIn:
                VStack(alignment: .leading, spacing: 4) {
                    pushRow("SIGNED IN", account.email.isEmpty ? "yes" : account.email)
                    pushRow("STRAVA", account.stravaConnected ? (account.user?.strava.athleteName ?? "connected") : "not connected")
                    pushRow("FTP", account.user?.ftp.map { "\($0.watts) W · \($0.test == "ramp" ? "ramp test" : "20-min test")" } ?? "no test yet")
                }
                .padding(10)
                .frame(maxWidth: .infinity, alignment: .leading)
                .pixelBox(fill: Color.black.opacity(0.45), border: Theme.lime, bevel: false)
                HStack(spacing: 8) {
                    if account.stravaConnected {
                        ChromeButton(title: "Disconnect Strava", glyph: "✕") { account.disconnectStrava() }
                    } else {
                        StravaConnectKey(account: account)
                    }
                    Spacer(minLength: 0)
                    ChromeButton(title: "Subscription", glyph: "↗") { account.openAccountPage() }
                }
                HStack(spacing: 8) {
                    ChromeButton(title: "Login settings", glyph: "⚙") { account.openLoginSettings() }
                    Spacer(minLength: 0)
                    ChromeButton(title: "Delete account", glyph: "✕", tint: Color(hex: 0xFF4B4B)) { confirmDeleteAccount() }
                    ChromeButton(title: "Sign out", glyph: "⎋") { account.signOut() }
                }
            }
            if !account.status.isEmpty {
                Text(account.status.uppercased())
                    .font(Theme.pixel(9, .heavy)).kerning(1)
                    .foregroundStyle(Theme.inkMuted)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(14)
        .frame(width: 420, alignment: .leading)
        .background(Theme.void)
    }

    #endif

    /// Push or trash the finished workout: through the TrainPane account when signed in,
    /// else the webhook in `push.json`. Pushing is the confirmation; the API uploads to
    /// Strava straight away.
    @ViewBuilder private func pushActions(_ recording: WorkoutRecording, _ payload: WorkoutPushPayload) -> some View {
        #if PRO
        if account.state == .signedIn {
            let job = account.job?.workoutId == payload.workoutId ? account.job : nil
            if !account.status.isEmpty {
                HStack(spacing: 8) {
                    // Spins from the push until Strava has the activity or refuses it.
                    if account.busy || job?.isUploading == true {
                        ProgressView().controlSize(.small).tint(Theme.lime)
                    }
                    Text(account.status.uppercased())
                        .font(Theme.pixel(9, .heavy)).kerning(1)
                        .foregroundStyle(Theme.inkMuted)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            HStack(spacing: 8) {
                switch job?.status {
                case nil:
                    if account.stravaConnected {
                        ChromeButton(title: "Push to Strava", glyph: "⇪", tint: Theme.lime) {
                            account.push(recording)
                            Usage.shared.workoutOutcome(.pushed)
                            sendEquipmentReport()
                        }
                    } else if account.webhookConfigured {
                        // No Strava: the workout goes to the athlete's webhook only.
                        ChromeButton(title: "Push", glyph: "⇪", tint: Theme.lime) {
                            account.push(recording)
                            Usage.shared.workoutOutcome(.pushed)
                            sendEquipmentReport()
                        }
                    } else {
                        StravaConnectKey(account: account)
                    }
                case "complete":
                    if let link = job?.stravaActivityUrl.flatMap(URL.init(string:)) {
                        // Strava's brand guidelines: links back read "View on Strava", in its orange.
                        ChromeButton(title: "View on Strava", glyph: "↗", tint: Color(hex: 0xFC5200)) { NSWorkspace.shared.open(link) }
                    }
                default:
                    EmptyView()
                }
                ChromeButton(title: "Save TCX…", glyph: "↓") { saveTcx(recording, payload) }
                Spacer(minLength: 0)
                ChromeButton(title: job == nil ? "Trash" : "Done", glyph: job == nil ? "✕" : "✓",
                             tint: job == nil ? Color(hex: 0xFF4B4B) : nil) {
                    // Pushing already sent it; a resend is answered with the same report.
                    if job == nil {
                        sendEquipmentReport()
                        Usage.shared.workoutOutcome(.trashed)
                    }
                    equipmentVerdicts = [:]
                    equipmentNotes = [:]
                    account.forgetJob()
                    sensors.discardPendingPush()
                    showPush = false
                }
            }
        } else {
            webhookActions(recording, payload)
        }
        #else
        webhookActions(recording, payload)
        #endif
    }

    /// Push to the webhook in `push.json`, save a TCX file, or trash the workout.
    @ViewBuilder private func webhookActions(_ recording: WorkoutRecording, _ payload: WorkoutPushPayload) -> some View {
        if !sensors.pushStatus.isEmpty {
            Text(sensors.pushStatus.uppercased())
                .font(Theme.pixel(9, .heavy)).kerning(1)
                .foregroundStyle(Theme.inkMuted)
                .fixedSize(horizontal: false, vertical: true)
        }
        HStack(spacing: 8) {
            ChromeButton(title: "Push to webhook", glyph: "⇪", tint: Theme.lime) {
                sensors.pushPendingWorkout()
                #if PRO
                Usage.shared.workoutOutcome(.pushed)
                #endif
            }
            ChromeButton(title: "Save TCX…", glyph: "↓") { saveTcx(recording, payload) }
            Spacer(minLength: 0)
            ChromeButton(title: "Trash", glyph: "✕", tint: Color(hex: 0xFF4B4B)) {
                #if PRO
                Usage.shared.workoutOutcome(.trashed)
                #endif
                sensors.discardPendingPush()
                showPush = false
            }
        }
    }

    /// Connection state at a glance on the key that opens the device popover.
    private var deviceKeyTitle: String {
        // Every device we own, not just one: with several connected the key lists them all
        // instead of flip-flopping between names.
        let names = sensors.peripherals
            .filter { sensors.connectedIDs.contains($0.identifier) }
            .compactMap { $0.name?.split(separator: " ").first.map(String.init) }
        if !names.isEmpty { return "Devices · \(names.joined(separator: ", "))" }
        return sensors.peripherals.isEmpty ? "Devices" : "Devices (\(sensors.peripherals.count))"
    }

    private var workoutPopover: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("START WORKOUT").font(Theme.pixel(9, .black)).kerning(2).foregroundStyle(Theme.inkFaint)
            ChromeButton(title: "Run", glyph: "▷", tint: Theme.lime) {
                sensors.startWorkout(.running)
                showWorkout = false
            }
            ChromeButton(title: "Ride", glyph: "◍", tint: Theme.lime) {
                sensors.startWorkout(.biking)
                showWorkout = false
            }
            // Band-pull swim work: heart rate only, pushed as a generic workout.
            ChromeButton(title: "Mock swim", glyph: "≈", tint: Theme.lime) {
                sensors.startWorkout(.mockSwim)
                showWorkout = false
            }
            Divider().overlay(Theme.inkFaint)
            planSection(heading: "PLANS")
            ChromeButton(title: "Create…", glyph: "✎", tint: Theme.violet) {
                showWorkout = false
                WorkoutCreatorWindow.show(sensors: sensors)
            }
        }
        .padding(14)
        .frame(width: 260, alignment: .leading)
        .background(Theme.void)
    }

    /// Under Stop: finish the workout, or keep it recording and change what drives it —
    /// leave the plan to ride or run free, or pick up another plan from here.
    private var stopPopover: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("WORKOUT").font(Theme.pixel(9, .black)).kerning(2).foregroundStyle(Theme.inkFaint)
            ChromeButton(title: "Finish workout", glyph: "■", tint: Color(hex: 0xFF4B4B)) {
                showStop = false
                sensors.stopWorkout()
            }
            if sensors.plan != nil {
                ChromeButton(title: sensors.snapshot.workoutMode == .running ? "End plan · Free run" : "End plan · Free ride",
                             glyph: "◍", tint: Theme.lime) {
                    sensors.endPlan()
                    showStop = false
                }
            }
            // A mock swim has no plans to follow.
            if sensors.snapshot.workoutMode != .mockSwim {
                Divider().overlay(Theme.inkFaint)
                planSection(heading: sensors.plan == nil ? "START A PLAN" : "SWITCH PLAN")
            }
        }
        .padding(14)
        .frame(width: 260, alignment: .leading)
        .background(Theme.void)
    }

    /// The plan library: the FTP tests and the plan files, to start a workout from or,
    /// during one, to take up from here. Only plans for the running workout's sport are
    /// offered; a file is only read when picked, so a wrong one says so then.
    @ViewBuilder private func planSection(heading: String) -> some View {
        HStack(spacing: 8) {
            Text(heading).font(Theme.pixel(9, .black)).kerning(2).foregroundStyle(Theme.inkFaint)
            Spacer(minLength: 0)
            // For .zwo plans, which give power as a share of FTP.
            Text("FTP").font(Theme.pixel(9, .black)).kerning(2).foregroundStyle(Theme.inkFaint)
            // Empty rather than 0 until there's an FTP.
            TextField("—", value: Binding(get: { ftpWatts > 0 ? ftpWatts : nil }, set: { ftpWatts = $0 ?? 0 }), format: .number)
                .textFieldStyle(.plain)
                .font(Theme.pixel(10, .heavy))
                .foregroundStyle(Theme.ink)
                .multilineTextAlignment(.trailing)
                .frame(width: 44)
                .padding(.horizontal, 6).padding(.vertical, 3)
                .background(Theme.panelDark)
                .overlay(Rectangle().stroke(Theme.ink.opacity(0.25), lineWidth: 1))
                .help("Your FTP in watts, for Zwift .zwo plans. FTP tests fill it in.")
            Text("W").font(Theme.pixel(9, .black)).foregroundStyle(Theme.inkFaint)
        }
        // Built in, so they are there with no files: the FTP tests.
        ForEach(Array(Self.builtins.enumerated()), id: \.offset) { _, plan in
            if sensors.fits(plan) {
                ChromeButton(title: plan.name(), glyph: "▲", tint: Theme.amber) { start(plan) }
            }
        }
        if planFiles.isEmpty {
            Text("NO .JSON OR .ZWO FILES IN ~/.config/trainpane/workouts")
                .font(Theme.pixel(9, .heavy)).kerning(1)
                .foregroundStyle(Theme.inkFaint)
                .fixedSize(horizontal: false, vertical: true)
        } else {
            // Labelled by file: a plan is validated when it is started, so one bad
            // file never hides the rest of the library.
            ForEach(planFiles, id: \.self) { url in
                HStack(spacing: 6) {
                    ChromeButton(title: url.deletingPathExtension().lastPathComponent, glyph: "▦", tint: Theme.amber) {
                        start(planAt: url)
                    }
                    // The creator writes TrainPane's own format; a Zwift file only rides.
                    if !PlanLibrary.isZwo(url) && !sensors.snapshot.workoutActive {
                        ChromeButton(title: "✎") {
                            showWorkout = false
                            WorkoutCreatorWindow.show(sensors: sensors, editing: url)
                        }
                        .help("Edit in the workout creator")
                    }
                    // Not mid-workout, when the list is for switching plans.
                    if !sensors.snapshot.workoutActive {
                        ChromeButton(title: "✕") { deletePlanFile(url) }
                            .help("Delete")
                    }
                }
            }
        }
        ChromeButton(title: "Open…", glyph: "▸") { openPlanFile() }
        if !planError.isEmpty {
            Text(planError.uppercased())
                .font(Theme.pixel(9, .heavy)).kerning(1)
                .foregroundStyle(Color(hex: 0xFF4B4B))
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func start(_ plan: WorkoutPlan) {
        guard sensors.fits(plan) else {
            planError = "That plan is for a \(plan.sport() == .bike ? "ride" : "run")"
            return
        }
        sensors.startWorkout(plan: plan)
        planError = ""
        showWorkout = false
        showStop = false
    }

    private func start(planAt url: URL) {
        do {
            start(try PlanLibrary.load(url))
        } catch PlanError.Invalid(let message) {
            // The generated error's description is its debug form; show the core's message.
            planError = message
        } catch {
            planError = error.localizedDescription
        }
    }

    /// From the Workout list, without opening the creator: to the Trash, after asking, then
    /// the list again without it.
    private func deletePlanFile(_ url: URL) {
        showWorkout = false
        let alert = NSAlert()
        alert.messageText = "Delete \(url.deletingPathExtension().lastPathComponent)?"
        alert.informativeText = "The plan moves to the Trash."
        alert.addButton(withTitle: "Delete")
        alert.addButton(withTitle: "Cancel")
        alert.buttons.first?.hasDestructiveAction = true
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        do {
            try FileManager.default.trashItem(at: url, resultingItemURL: nil)
            SessionLog.shared.info("plan", "Deleted \(url.path)")
        } catch {
            SessionLog.shared.error("plan", "Cannot delete \(url.path): \(error.localizedDescription)")
            NSAlert(error: error).runModal()
        }
        planFiles = PlanLibrary.list(zwo: true)
        planError = ""
        showWorkout = true
    }

    private func openPlanFile() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.json] + [UTType(filenameExtension: "zwo")].compactMap { $0 }
        panel.allowsMultipleSelection = false
        panel.directoryURL = PlanLibrary.directory
        guard panel.runModal() == .OK, let url = panel.url else { return }
        start(planAt: url)
    }

    /// Saves a copy of this session's log wherever the athlete picks — to attach to a bug
    /// report, say. The live file keeps being written.
    private func exportLog() {
        let log = SessionLog.shared
        let panel = NSSavePanel()
        panel.nameFieldStringValue = log.fileURL.lastPathComponent
        panel.allowedContentTypes = [.log]
        panel.directoryURL = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Desktop")
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            try log.export(to: url)
            log.info("log", "Exported to \(url.path)")
        } catch {
            log.error("log", "Export to \(url.path) failed: \(error.localizedDescription)")
        }
    }

    /// Saves the finished workout as a TCX file for uploading by hand to Strava, Garmin
    /// Connect or intervals.icu. Every sample is kept, unlike the pushed payload.
    private func saveTcx(_ recording: WorkoutRecording, _ payload: WorkoutPushPayload) {
        let log = SessionLog.shared
        let panel = NSSavePanel()
        // "2026-10-06T17:30:05" → "TrainPane 2026-10-06 1730 Indoor ride.tcx"
        let stamp = payload.startDateLocal.prefix(16).replacingOccurrences(of: "T", with: " ").replacingOccurrences(of: ":", with: "")
        panel.nameFieldStringValue = "TrainPane \(stamp) \(payload.name).tcx"
        panel.allowedContentTypes = [UTType(filenameExtension: "tcx") ?? .xml]
        panel.directoryURL = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Downloads")
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            try recording.tcx().write(to: url, atomically: true, encoding: .utf8)
            log.info("workout", "Saved TCX to \(url.path)")
        } catch {
            log.error("workout", "Saving TCX to \(url.path) failed: \(error.localizedDescription)")
        }
    }

    #if PRO
    private var extrasPopover: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("OPTIONAL PANELS").font(Theme.pixel(9, .black)).kerning(2).foregroundStyle(Theme.inkFaint)
            Text("NOT TIED TO A SENSOR CONNECTION")
                .font(Theme.pixel(8, .heavy)).kerning(1)
                .foregroundStyle(Theme.inkFaint)
                .fixedSize(horizontal: false, vertical: true)
            Divider().overlay(Theme.inkFaint)
            ForEach(ExtraPanelID.offered) { id in
                let isOn = extras.visible.contains(id)
                ChromeButton(
                    title: isOn ? "\(id.title) · On" : id.title,
                    glyph: id.glyph,
                    tint: isOn ? Theme.violet : nil
                ) {
                    extras.toggle(id)
                }
            }
        }
        .padding(14)
        .frame(width: 220, alignment: .leading)
        .background(Theme.void)
    }
    #endif

    private var devicePopover: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Text("CONNECTIONS").font(Theme.pixel(10, .black)).kerning(2).foregroundStyle(Theme.cyan)
                Spacer(minLength: 0)
                ChromeButton(title: showAllDevices ? "All devices · On" : "All devices", glyph: "◇",
                             tint: showAllDevices ? Theme.violet : nil) {
                    showAllDevices.toggle()
                    sensors.scan()
                }
                ChromeButton(title: "Scan", glyph: "◎", tint: Theme.cyan, action: sensors.scan)
            }
            statusPill
            deviceList
            Text(showAllDevices
                 ? "SHOWING EVERY NAMED BLUETOOTH DEVICE. TRAINPANE READS STANDARD FITNESS DATA (HEART RATE, POWER, CADENCE, FTMS, FOOTPODS) FROM WHATEVER YOU CONNECT."
                 : "SHOWING FITNESS EQUIPMENT. NOT LISTED? TURN ON ALL DEVICES.")
                .font(Theme.pixel(8, .heavy)).kerning(1)
                .foregroundStyle(Theme.inkFaint)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(14)
        .frame(width: 460, alignment: .leading)
        .background(Theme.void)
    }

    /// Opens by itself when a workout ends: shows what would be sent, then pushes it to
    /// Strava through the TrainPane account (or the webhook in `push.json`) or trashes it.
    @ViewBuilder private var pushPopover: some View {
        if let recording = sensors.pendingPush {
            let payload = recording.payload()
            VStack(alignment: .leading, spacing: 10) {
                Text(Self.pushHeading).font(Theme.pixel(10, .black)).kerning(2).foregroundStyle(Color(hex: 0xFF8A3D))
                VStack(alignment: .leading, spacing: 4) {
                    if let ftp = recording.ftpEstimate() {
                        pushRow("FTP", Self.ftpText(ftp))
                    }
                    pushRow("ACTIVITY", "\(payload.name) · \(payload.sportType)")
                    pushRow("START", payload.startDateLocal)
                    pushRow("ELAPSED", formatClock(seconds: payload.elapsedTime))
                    pushRow("WORKING", formatClock(seconds: payload.movingTime))
                    pushRow("DISTANCE", String(format: "%.2f km · %.2f mi", payload.distance / 1000, payload.distance / 1609.344))
                    if payload.summary.avgPowerWatts > 0 {
                        pushRow("POWER", "avg \(Int(payload.summary.avgPowerWatts)) W · max \(Int(payload.summary.maxPowerWatts)) W")
                    }
                    if payload.summary.avgHeartRateBpm > 0 {
                        pushRow("HEART", "avg \(Int(payload.summary.avgHeartRateBpm)) · max \(Int(payload.summary.maxHeartRateBpm)) bpm")
                    }
                    if payload.summary.avgCadenceRpm > 0 {
                        pushRow("CADENCE", "avg \(Int(payload.summary.avgCadenceRpm)) rpm")
                    }
                    pushRow("SAMPLES", "\(payload.samples.count) sent of \(payload.summary.sampleCount) recorded")
                }
                .padding(10)
                .frame(maxWidth: .infinity, alignment: .leading)
                .pixelBox(fill: Color.black.opacity(0.45), border: Color(hex: 0xFF8A3D), bevel: false)
                pushNoteField(recording, workoutId: payload.workoutId)
                #if PRO
                if account.state == .signedIn { equipmentSection }
                #endif
                pushActions(recording, payload)
            }
            .padding(14)
            .frame(width: 420, alignment: .leading)
            .background(Theme.void)
        }
    }

    /// The activity's description: nothing unless the athlete writes something.
    private func pushNoteField(_ recording: WorkoutRecording, workoutId: String) -> some View {
        TextField("Note for the activity (optional)", text: Binding(
            get: { pushNotes[workoutId] ?? "" },
            set: { note in
                let kept = String(note.prefix(2000))
                pushNotes = [workoutId: kept]
                recording.setNote(note: kept)
            }
        ), axis: .vertical)
        .lineLimit(2...5)
        .textFieldStyle(.plain)
        .font(Theme.pixel(10, .heavy))
        .foregroundStyle(Theme.ink)
        .padding(.horizontal, 8).padding(.vertical, 6)
        .background(Theme.panelDark)
        .overlay(Rectangle().stroke(Theme.ink.opacity(0.25), lineWidth: 1))
    }

    #if PRO
    private static let pushHeading = "PUSH TO STRAVA?"
    #else
    private static let pushHeading = "PUSH WORKOUT?"
    #endif

    #if PRO
    /// Each device the workout used, to mark as worked or not, and the setting that sends
    /// the marks (with how each device held up) to TrainPane for the supported hardware list.
    @ViewBuilder private var equipmentSection: some View {
        let devices = sensors.equipment.workoutDevices()
        if !devices.isEmpty {
            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Text("EQUIPMENT").font(Theme.pixel(9, .black)).kerning(1.4).foregroundStyle(Theme.inkFaint)
                    Spacer()
                    Text("WORKED?").font(Theme.pixel(9, .black)).kerning(1.4).foregroundStyle(Theme.inkFaint)
                }
                ForEach(devices, id: \.id) { device in
                    VStack(alignment: .leading, spacing: 4) {
                        HStack(spacing: 6) {
                            VStack(alignment: .leading, spacing: 1) {
                                Text(device.name.isEmpty ? "UNNAMED DEVICE" : device.name.uppercased())
                                    .font(Theme.pixel(10, .heavy)).foregroundStyle(Theme.ink).lineLimit(1)
                                Text(Self.roleText(device.roles))
                                    .font(Theme.pixel(8, .heavy)).foregroundStyle(Theme.inkMuted).lineLimit(1)
                            }
                            Spacer(minLength: 6)
                            verdictKey("✓", device.id, true, Theme.lime)
                            verdictKey("✕", device.id, false, Color(hex: 0xFF4B4B))
                        }
                        if equipmentVerdicts[device.id] == false {
                            TextField("What went wrong? (optional)", text: Binding(
                                get: { equipmentNotes[device.id] ?? "" },
                                set: { equipmentNotes[device.id] = String($0.prefix(200)) }
                            ))
                            .textFieldStyle(.plain)
                            .font(Theme.pixel(10, .heavy))
                            .foregroundStyle(Theme.ink)
                            .padding(.horizontal, 6).padding(.vertical, 4)
                            .background(Theme.panelDark)
                            .overlay(Rectangle().stroke(Theme.ink.opacity(0.25), lineWidth: 1))
                        }
                    }
                }
                Toggle(isOn: $sensors.shareEquipmentReports) {
                    Text("Share equipment reports with TrainPane")
                        .font(Theme.pixel(9, .heavy)).foregroundStyle(Theme.inkMuted)
                }
                .toggleStyle(.checkbox)
                .help("Sends which devices this workout used, their make and firmware, how often they dropped, and your ✓ or ✕. No workout data. Help → Equipment Reports… shows what was sent.")
            }
            .padding(10)
            .frame(maxWidth: .infinity, alignment: .leading)
            .pixelBox(fill: Color.black.opacity(0.35), border: Theme.ink.opacity(0.3), bevel: false)
        }
    }

    private func verdictKey(_ glyph: String, _ id: String, _ worked: Bool, _ tint: Color) -> some View {
        let lit = equipmentVerdicts[id] == worked
        return Button {
            // A second press on the lit key clears the mark.
            equipmentVerdicts[id] = lit ? nil : worked
        } label: {
            Text(glyph)
                .font(Theme.pixel(11, .black))
                .foregroundStyle(lit ? Theme.panelDark : tint)
                .frame(width: 26, height: 20)
                .background(lit ? tint : Theme.panel)
                .overlay(Rectangle().stroke(tint.opacity(0.6), lineWidth: 1))
        }
        .buttonStyle(.plain)
    }

    static func roleText(_ roles: [EquipmentRole]) -> String {
        roles.map { role -> String in
            switch role {
            case .power: return "power"
            case .cadence: return "cadence"
            case .speed: return "speed"
            case .incline: return "incline"
            case .distance: return "distance"
            case .heartRate: return "heart rate"
            case .footpod: return "footpod"
            case .erg: return "ERG"
            case .gearing: return "gearing"
            case .controls: return "controls"
            }
        }.joined(separator: " · ").uppercased()
    }

    /// Sends the equipment report for the finished workout when sharing is on. Once per
    /// workout: the API keeps the first and answers a resend with it.
    private func sendEquipmentReport() {
        let verdicts = sensors.equipment.workoutDevices().map { device in
            EquipmentVerdict(id: device.id, worked: equipmentVerdicts[device.id], note: equipmentNotes[device.id] ?? "")
        }
        guard let json = sensors.equipmentReport(verdicts: verdicts) else { return }
        account.sendEquipmentReport(json)
    }
    #endif

    /// The FTP tests, listed above the plan files.
    private static let builtins = builtinPlans()

    /// "233 W · 75% of best 1-min power, 310 W"
    static func ftpText(_ ftp: FtpEstimate) -> String {
        "\(ftp.ftpWatts) W · \(Int((ftp.factor * 100).rounded()))% of best \(ftp.windowSeconds / 60)-min power, \(Int(ftp.bestWatts.rounded())) W"
    }

    private func pushRow(_ label: String, _ value: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text(label).font(Theme.pixel(9, .black)).kerning(1.4).foregroundStyle(Theme.inkFaint)
                .frame(width: 74, alignment: .leading)
            Text(value).font(Theme.pixel(10, .heavy)).foregroundStyle(Theme.ink)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
    }

    /// Removed panels are left out of both the canvas and the minimized bar.
    private var expandedPanels: [(id: PanelID, content: PanelContent)] {
        visiblePanels.filter { !layout.removed.contains($0.id) && layout.panels[$0.id]?.minimized != true }
    }

    private var minimizedPanels: [(id: PanelID, content: PanelContent)] {
        visiblePanels.filter { !layout.removed.contains($0.id) && layout.panels[$0.id]?.minimized == true }
    }

    /// Minimized chips dragged out onto the canvas, where they stay.
    private var placedChips: [(id: PanelID, content: PanelContent)] {
        minimizedPanels.filter { layout.panels[$0.id]?.chipX != nil && chipDrag?.id != $0.id }
    }

    /// Minimized chips still in the bar along the bottom.
    private var barChips: [(id: PanelID, content: PanelContent)] {
        minimizedPanels.filter { layout.panels[$0.id]?.chipX == nil && chipDrag?.id != $0.id }
    }

    /// Every removed panel, in panel order; a click brings it back as it was, minimized
    /// or not. Lists panels whose sensor is not connected too, so nothing is lost.
    private var removedPopover: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("REMOVED PANELS").font(Theme.pixel(9, .black)).kerning(2).foregroundStyle(Theme.inkFaint)
            Text("CLICK ONE TO BRING IT BACK")
                .font(Theme.pixel(8, .heavy)).kerning(1)
                .foregroundStyle(Theme.inkFaint)
                .fixedSize(horizontal: false, vertical: true)
            Divider().overlay(Theme.inkFaint)
            ForEach(PanelID.allCases.filter { layout.removed.contains($0) }, id: \.self) { id in
                ChromeButton(title: id.name, glyph: id.glyph, tint: id.tint) {
                    layout.restore(id)
                    if layout.removed.isEmpty { showRemoved = false }
                }
            }
            if layout.removed.count > 1 {
                ChromeButton(title: "Bring all back", glyph: "↺") {
                    layout.removed = []
                    showRemoved = false
                }
            }
        }
        .padding(14)
        .frame(width: 220, alignment: .leading)
        .background(Theme.void)
    }

    /// A settable binding into the persisted layout for one panel, so `MovablePanel` can
    /// drive move/resize/minimize straight into `LayoutStore`.
    private func panelBinding(_ id: PanelID) -> Binding<PanelState> {
        Binding(
            get: { layout.panels[id] ?? LayoutStore.defaults[id] ?? PanelState(x: 0.5, y: 0.5) },
            set: { layout.panels[id] = $0 }
        )
    }

    private var panelCanvas: some View {
        GeometryReader { geo in
            ZStack {
                if !transparent && expandedPanels.isEmpty && minimizedPanels.isEmpty { canvasEmptyState }
                ForEach(expandedPanels, id: \.id) { panel in
                    MovablePanel(
                        geometry: panelBinding(panel.id),
                        canvas: geo.size,
                        customizing: layout.customizing && !transparent,
                        config: PanelConfig(
                            title: panel.content.title,
                            glyph: panel.id.glyph,
                            tint: panel.id.tint,
                            baseSize: PanelMetrics.size,
                            fixedSize: true,
                            minimizable: true,
                            removable: true,
                            toggle: panel.content.toggle,
                            nudge: panel.content.nudge,
                            segments: panel.content.segments,
                            peek: panel.content.peek,
                            sections: panel.content.sections
                        ),
                        onRemove: { layout.remove(panel.id) }
                    ) {
                        PanelReadout(content: panel.content, tint: panel.id.tint)
                    }
                }
                ForEach(placedChips, id: \.id) { panel in
                    if let state = layout.panels[panel.id], let x = state.chipX, let y = state.chipY {
                        chip(panel).position(x: x * geo.size.width, y: y * geo.size.height)
                    }
                }
                if let drag = chipDrag, let panel = minimizedPanels.first(where: { $0.id == drag.id }) {
                    chip(panel).position(drag.location)
                }
                #if PRO
                if extras.visible.contains(.countdown) {
                    RaceCountdownPanel(
                        store: raceCountdown,
                        canvas: geo.size,
                        customizing: layout.customizing && !transparent,
                        onClose: { extras.toggle(.countdown) }
                    )
                }
                if extras.visible.contains(.whiteboard) {
                    WhiteboardPanel(
                        canvas: geo.size,
                        customizing: layout.customizing && !transparent,
                        onClose: { extras.toggle(.whiteboard) }
                    )
                }
                if extras.visible.contains(.webPage) {
                    WebPagePanel(
                        store: webPage,
                        canvas: geo.size,
                        customizing: layout.customizing && !transparent,
                        onClose: { extras.toggle(.webPage) }
                    )
                }
                if extras.visible.contains(.stopwatch) {
                    StopwatchPanel(
                        canvas: geo.size,
                        customizing: layout.customizing && !transparent,
                        onClose: { extras.toggle(.stopwatch) }
                    )
                }
                if extras.visible.contains(.landscape) {
                    LandscapePanel(
                        store: landscape,
                        sensors: sensors,
                        km: distanceKm,
                        canvas: geo.size,
                        customizing: layout.customizing && !transparent,
                        onClose: { extras.toggle(.landscape) }
                    )
                }
                if extras.visible.contains(.territory) {
                    TerritoryPanel(
                        store: territory,
                        sensors: sensors,
                        account: account,
                        canvas: geo.size,
                        customizing: layout.customizing && !transparent,
                        onClose: { extras.toggle(.territory) }
                    )
                }
                #endif
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(canvasBackground)
            .overlay(alignment: .bottom) {
                if !barChips.isEmpty { minimizedBar }
            }
            #if PRO
            // Over the panels and under the toolbar, which keeps the account keys.
            .overlay {
                if askingForSupport { supportAsk }
            }
            #endif
            // Above every panel and the minimized bar, so it can't be buried.
            .overlay {
                // Inset from the canvas border by the padding below.
                MovableToolbar(state: $layout.toolbar, canvas: CGSize(width: geo.size.width - 16, height: geo.size.height - 16)) { vertical in
                    controls(vertical: vertical)
                }
                .padding(8)
                .modifier(ChromeVisibility(hidden: transparent))
            }
            // Shared by the canvas and the bar, so a chip drags from one to the other.
            .coordinateSpace(name: Self.canvasSpace)
            .onAppear { canvasSize = geo.size }
            .onChange(of: geo.size) { canvasSize = $0 }
        }
        .frame(minHeight: 320)
    }

    private static let canvasSpace = "panelCanvas"
    /// Dropping a chip this close to the bottom puts it back in the minimized bar.
    private static let barDropHeight: CGFloat = 44

    /// A minimized chip: a click restores its panel while customizing, ✕ removes it, and a
    /// drag moves it anywhere on the canvas (or back into the bar along the bottom).
    private func chip(_ panel: (id: PanelID, content: PanelContent)) -> some View {
        let customizing = layout.customizing && !transparent
        return MinimizedChip(id: panel.id, content: panel.content, restorable: customizing) {
            guard let state = layout.panels[panel.id] else { return }
            layout.panels[panel.id] = state.restored()
        } onRemove: {
            layout.remove(panel.id)
        }
        .gesture(
            DragGesture(minimumDistance: 4, coordinateSpace: .named(Self.canvasSpace))
                .onChanged { value in
                    guard customizing else { return }
                    chipDrag = (panel.id, value.location)
                }
                .onEnded { value in
                    defer { chipDrag = nil }
                    guard customizing, let state = layout.panels[panel.id],
                          canvasSize.width > 0, canvasSize.height > 0 else { return }
                    if value.location.y > canvasSize.height - Self.barDropHeight {
                        layout.panels[panel.id] = state.withChip(at: nil)
                    } else {
                        let x = min(max(value.location.x / canvasSize.width, 0.03), 0.97)
                        let y = min(max(value.location.y / canvasSize.height, 0.03), 0.97)
                        layout.panels[panel.id] = state.withChip(at: CGPoint(x: x, y: y))
                    }
                }
        )
    }

    /// Minimized fields stay readable as a compact strip; while customizing, a chip
    /// restores its panel to the position and scale it had before, or drags out of the
    /// strip onto the canvas.
    private var minimizedBar: some View {
        HStack(spacing: 6) {
            ForEach(barChips, id: \.id) { panel in chip(panel) }
            Spacer(minLength: 0)
        }
        .padding(8)
    }

    @ViewBuilder private var canvasBackground: some View {
        if transparent {
            Color.clear
        } else {
            ZStack {
                Rectangle().fill(Color.black.opacity(0.55))
                PixelGrid(step: 16, color: (layout.customizing ? Theme.magenta : Theme.cyan).opacity(0.14))
                Scanlines(spacing: 4, opacity: 0.14)
                Rectangle().strokeBorder(layout.customizing ? Theme.magenta : Theme.ink.opacity(0.22), lineWidth: 2)
            }
        }
    }

    #if PRO
    /// Over the panels after the trial, until Not now: paying is optional, so this only
    /// asks. Subscribing happens on the account page, never in the app.
    private var supportAsk: some View {
        VStack(spacing: 14) {
            Text("♥ SUPPORT TRAINPANE")
                .font(Theme.pixel(17, .black)).kerning(4)
                .foregroundStyle(Theme.magenta)
                .phosphor(Theme.magenta, radius: 9)
            Text("YOUR 30-DAY TRIAL IS OVER, AND TRAINPANE KEEPS WORKING EITHER WAY. IF IT'S EARNED A PLACE IN YOUR TRAINING, $1.99 A MONTH KEEPS IT GOING")
                .font(Theme.pixel(10, .heavy)).kerning(1.6)
                .foregroundStyle(Theme.inkMuted)
                .multilineTextAlignment(.center)
                .frame(maxWidth: 460)
            HStack(spacing: 10) {
                ChromeButton(title: "Support", glyph: "↗", tint: Theme.lime) { account.supportFromAsk() }
                ChromeButton(title: "Not now", glyph: "✕") { account.dismissSupportAsk() }
            }
        }
        .padding(24)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        // Opaque, so the panels underneath neither show nor take clicks until it's closed.
        .background(Theme.void.opacity(0.96))
    }
    #endif

    private var canvasEmptyState: some View {
        VStack(spacing: 8) {
            Text("◎ NO SIGNAL")
                .font(Theme.pixel(17, .black)).kerning(4)
                .foregroundStyle(Theme.magenta)
                .phosphor(Theme.magenta, radius: 9)
            Text("CONNECT A SENSOR")
                .font(Theme.pixel(10, .heavy)).kerning(1.6)
                .foregroundStyle(Theme.inkFaint)
        }
    }

    /// Live links first, then advertisers. Connected devices are listed whatever their
    /// name, so anything holding the trainer is visible.
    private var deviceList: some View {
        ScrollView {
            VStack(spacing: 4) {
                if sensors.peripherals.isEmpty {
                    Text("NO DEVICES FOUND — PRESS SCAN")
                        .font(Theme.pixel(10, .heavy)).kerning(1.2)
                        .foregroundStyle(Theme.inkFaint)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(.vertical, 8)
                } else {
                    ForEach(sensors.listedDevices, id: \.peripheral.identifier) { entry in
                        DeviceRow(name: entry.peripheral.name ?? "Unnamed device", link: entry.link,
                                  detail: entry.link == .mine ? sensors.deviceDetail(entry.peripheral.identifier) : nil) {
                            if entry.link == .mine {
                                sensors.disconnect(entry.peripheral)
                            } else {
                                sensors.connect(entry.peripheral)
                                showDevices = false
                            }
                        }
                    }
                }
            }
            .padding(8)
        }
        .frame(height: 132)
        .pixelBox(fill: Color.black.opacity(0.45), border: Theme.cyan, bevel: false)
    }
}

final class PassThroughContentView: NSView {
    var transparent = false
    /// On-screen frames of every expanded movable panel (window-root coords, y-down).
    var panelFrames: [CGRect] = []

    override func hitTest(_ point: NSPoint) -> NSView? {
        guard !transparent || isInteractive(point) else { return nil }
        return super.hitTest(point)
    }

    func isInteractive(_ point: NSPoint) -> Bool {
        // The Opaque key is among these frames: it reports its own, whatever its width.
        return panelFrames.contains { frame in
            // Flip: SwiftUI measures y downward from the top; AppKit measures up.
            NSRect(x: frame.minX, y: bounds.height - frame.maxY, width: frame.width, height: frame.height).contains(point)
        }
    }
}

struct WindowAccessor: NSViewRepresentable {
    let transparent: Bool
    let panelFrames: [CGRect]
    /// Turns the overlay off, from the app's window brought back while it's on.
    let exitOverlay: () -> Void

    final class Coordinator {
        var exitOverlay: (() -> Void)?
        private weak var window: NSWindow?
        private weak var contentView: PassThroughContentView?
        private var mouseMonitor: Any?
        private var overlayPanel: OverlayPanel?

        deinit {
            if let mouseMonitor { NSEvent.removeMonitor(mouseMonitor) }
        }

        /// Puts the content in the overlay panel, over the same spot on screen, or back in
        /// the app's window. Does nothing when it is already where it belongs.
        func moveContent(_ contentView: PassThroughContentView, toOverlay overlay: Bool, from main: NSWindow) {
            if overlay, contentView.window === main {
                let panel = overlayPanel ?? OverlayPanel(over: main)
                overlayPanel = panel
                panel.setFrame(main.convertToScreen(contentView.frame), display: false)
                // Shown if the app's window comes back (the Dock, say) while the panels float.
                main.contentView = NSHostingView(rootView: OverlayExitView { [weak self] in self?.exitOverlay?() })
                panel.contentView = contentView
                main.orderOut(nil)
                panel.orderFrontRegardless()
                panel.makeKey()
            } else if !overlay, let panel = overlayPanel, contentView.window === panel {
                panel.contentView = NSView()
                main.contentView = contentView
                panel.orderOut(nil)
                // The overlay never activates the app, so another app is usually in front:
                // bring TrainPane forward too, or its window lands behind that app's.
                NSApp.activate(ignoringOtherApps: true)
                main.makeKeyAndOrderFront(nil)
            }
        }

        func update(window: NSWindow, contentView: PassThroughContentView) {
            self.window = window
            self.contentView = contentView
            if mouseMonitor == nil {
                mouseMonitor = NSEvent.addGlobalMonitorForEvents(matching: [.mouseMoved]) { [weak self] _ in
                    DispatchQueue.main.async { self?.updateMousePassThrough() }
                }
            }
            updateMousePassThrough()
        }

        private func updateMousePassThrough() {
            guard let window, let contentView else { return }
            guard contentView.transparent else {
                window.ignoresMouseEvents = false
                return
            }
            let point = window.convertPoint(fromScreen: NSEvent.mouseLocation)
            window.ignoresMouseEvents = !contentView.isInteractive(point)
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        DispatchQueue.main.async { configure(view.window, coordinator: context.coordinator) }
        return view
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        DispatchQueue.main.async { configure(nsView.window, coordinator: context.coordinator) }
    }

    private func configure(_ window: NSWindow?, coordinator: Coordinator) {
        coordinator.exitOverlay = exitOverlay
        guard let window else { return }
        let contentView: PassThroughContentView
        if let existing = window.contentView as? PassThroughContentView {
            contentView = existing
        } else if let hostedContent = window.contentView {
            contentView = PassThroughContentView(frame: hostedContent.frame)
            contentView.autoresizingMask = [.width, .height]
            window.contentView = contentView
            hostedContent.frame = contentView.bounds
            hostedContent.autoresizingMask = [.width, .height]
            contentView.addSubview(hostedContent)
        } else {
            return
        }
        contentView.transparent = transparent
        contentView.panelFrames = panelFrames
        // While the overlay is on, this view sits in the overlay panel, not the app's window.
        let main = (window as? OverlayPanel)?.appWindow ?? window
        main.isOpaque = !transparent
        main.level = transparent ? .floating : .normal
        main.backgroundColor = transparent ? .clear : .windowBackgroundColor
        main.hasShadow = !transparent
        // Make the title bar disappear in transparent mode for a minimal, chrome-free
        // overlay. `.fullSizeContentView` is deliberately never toggled: it changes the
        // content rect by the title bar height, which shifted every panel on switching.
        main.titlebarAppearsTransparent = transparent
        main.titleVisibility = transparent ? .hidden : .visible
        for button in [NSWindow.ButtonType.closeButton, .miniaturizeButton, .zoomButton] {
            main.standardWindowButton(button)?.isHidden = transparent
        }
        coordinator.moveContent(contentView, toOverlay: transparent, from: main)
        coordinator.update(window: contentView.window ?? main, contentView: contentView)
    }
}

/// The app's window while the overlay is on: the panels are in `OverlayPanel`, so this is
/// only seen when the window is brought back, and it offers the way out.
private struct OverlayExitView: View {
    let exit: () -> Void

    var body: some View {
        VStack(spacing: 14) {
            Button(action: exit) {
                Text("▣  EXIT OVERLAY")
                    .font(Theme.pixel(22, .black)).kerning(3)
                    .foregroundStyle(Theme.cyan)
                    .phosphor(Theme.cyan, radius: 8)
                    .padding(.horizontal, 34).padding(.vertical, 20)
                    .pixelBox(fill: Color.black.opacity(0.55), border: Theme.cyan, bevel: true)
            }
            .buttonStyle(.plain)
            .keyboardShortcut(.defaultAction)
            Text("YOUR PANELS ARE FLOATING OVER YOUR OTHER APPS")
                .font(Theme.pixel(10, .heavy)).kerning(1.6)
                .foregroundStyle(Theme.inkFaint)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(CRTBackground())
    }
}

/// The overlay's window. macOS lets only a non-activating panel float over another app's
/// full-screen Space (a full-screen video, say), so the content moves here while the
/// overlay is on and back to the app's window when it goes off.
final class OverlayPanel: NSPanel {
    private(set) weak var appWindow: NSWindow?

    init(over main: NSWindow) {
        super.init(contentRect: main.frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        appWindow = main
        level = .floating
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        isOpaque = false
        backgroundColor = .clear
        hasShadow = false
        hidesOnDeactivate = false
        isReleasedWhenClosed = false
    }

    /// Key, so Escape and the gear-shift keys still reach the overlay.
    override var canBecomeKey: Bool { true }

    /// While you're in another app the overlay isn't key, and AppKit would spend the first
    /// press only on making it key: SwiftUI gestures don't take first-mouse clicks, so a
    /// held key like SHOW never registered. Becoming key first lets that press through,
    /// and a non-activating panel takes key without pulling the app forward.
    override func sendEvent(_ event: NSEvent) {
        if !isKeyWindow, [.leftMouseDown, .rightMouseDown, .otherMouseDown].contains(event.type) {
            makeKey()
        }
        super.sendEvent(event)
    }
}
