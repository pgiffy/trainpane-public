import SwiftUI
import CoreBluetooth
import AppKit

// First-run setup: what TrainPane is, the safety warning (which has to be accepted before
// anything else), Bluetooth and pairing, the TrainPane account and Strava, and units.
// Shown as a sheet until finished; Help → Setup & Safety… shows it again.

enum Onboarding {
    /// Raise this when the safety text changes materially, so everyone sees it again.
    static let version = 1
    static let completedKey = "onboardingVersion"

    /// Shows the setup sheet again, e.g. from the Help menu.
    static func reopen() { UserDefaults.standard.set(0, forKey: completedKey) }
}

struct OnboardingView: View {
    @ObservedObject var sensors: SensorStore
    #if PRO
    @ObservedObject var account: AccountStore
    #endif
    @Binding var distanceKm: Bool
    let finish: () -> Void

    private enum Step: Int, CaseIterable {
        case welcome, safety, devices
        #if PRO
        case account
        #endif
        case units

        var title: String {
            switch self {
            case .welcome: return "WELCOME"
            case .safety: return "SAFETY"
            case .devices: return "DEVICES"
            #if PRO
            case .account: return "STRAVA"
            #endif
            case .units: return "UNITS"
            }
        }
    }

    @AppStorage(DeviceFilter.showAllKey) private var showAllDevices = false
    @State private var step = Step.welcome
    @State private var safetyAccepted = false
    @State private var finished = false
    #if PRO
    @AppStorage(Usage.enabledKey) private var shareUsage = false
    #endif

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            progress
            Group {
                switch step {
                case .welcome: welcome
                case .safety: safety
                case .devices: devices
                #if PRO
                case .account: accountStep
                #endif
                case .units: units
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            footer
        }
        .padding(22)
        .frame(width: 560, height: 520, alignment: .topLeading)
        #if PRO
        .onDisappear { Usage.shared.onboarding(furthest: step.title.lowercased(), finished: finished) }
        #endif
        .background(Theme.void)
        .preferredColorScheme(.dark)
    }

    // MARK: Steps

    private var welcome: some View {
        VStack(alignment: .leading, spacing: 12) {
            heading("Only the numbers you want, right where you want them")
            paragraph("TrainPane reads your trainer, treadmill and heart-rate strap over Bluetooth and shows live power, pace and heart rate in panels you can arrange. The Overlay key makes the window see-through, so the panels float over a show, a video or your work.")
            paragraph("It can run structured workouts in ERG mode, and when a workout ends it asks whether to push it to Strava or trash it.")
            paragraph("Every control is on one toolbar. Drag it by its ⣿ TRAINPANE grip to any edge or corner, and ⇅ stands it up as a column, so your panels get the rest of the window. Overlay mode hides it.")
            paragraph("This takes about a minute. You can skip the optional steps and come back with Help → Setup & Safety….")
        }
    }

    private var safety: some View {
        VStack(alignment: .leading, spacing: 10) {
            heading("Before you train")
            bullet("In ERG mode, TrainPane sets your bike trainer's resistance, which can rise quickly at the start of an interval. It never controls a treadmill: it only reads its speed and incline.")
            bullet("Stay alert and in control. Use your equipment's safety features, such as a treadmill's safety key, and know how to stop it quickly.")
            bullet("Bluetooth and software can fail. Never rely on TrainPane to stop or slow your equipment.")
            bullet("Check with a doctor before starting a training program. Stop at once if you feel faint, dizzy, short of breath or in pain.")
            bullet("The numbers come from your sensors and may be inaccurate. Don't use them for medical decisions.")
            HStack(spacing: 14) {
                Link("Terms of service", destination: URL(string: "https://trainpane.com/terms/")!)
                Link("Privacy policy", destination: URL(string: "https://trainpane.com/privacy/")!)
            }
            .font(Theme.pixel(10, .heavy))
            .tint(Theme.cyan)
            Toggle(isOn: $safetyAccepted) {
                Text("I understand, and I use TrainPane with my equipment at my own risk.")
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(Theme.ink)
            }
            .toggleStyle(.checkbox)
            .tint(Theme.lime)
            .padding(.top, 4)
        }
    }

    private var devices: some View {
        VStack(alignment: .leading, spacing: 12) {
            heading("Bluetooth and your devices")
            HStack(spacing: 10) {
                statusLight(bluetoothColor)
                Text(bluetoothSummary.uppercased())
                    .font(Theme.pixel(10, .heavy)).kerning(1)
                    .foregroundStyle(Theme.ink)
                    .fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 0)
                if CBManager.authorization == .denied || CBManager.authorization == .restricted {
                    ChromeButton(title: "Open Settings", glyph: "⚙", tint: Theme.amber) { openBluetoothSettings() }
                } else {
                    ChromeButton(title: "Scan", glyph: "◎", tint: Theme.cyan, action: sensors.scan)
                }
            }
            paragraph("Wake your trainer or treadmill and put on your heart-rate strap, then click a device to connect. Close Zwift and other training apps first: many devices take one connection at a time. You can pair more later from the Devices key on the toolbar.")
            HStack(spacing: 10) {
                ChromeButton(title: showAllDevices ? "All devices · On" : "All devices", glyph: "◇",
                             tint: showAllDevices ? Theme.violet : nil) {
                    showAllDevices.toggle()
                    sensors.scan()
                }
                Text(showAllDevices ? "SHOWING EVERY NAMED BLUETOOTH DEVICE" : "NOT LISTED? SHOW ALL DEVICES")
                    .font(Theme.pixel(8, .heavy)).kerning(1)
                    .foregroundStyle(Theme.inkFaint)
            }
            ScrollView {
                VStack(spacing: 4) {
                    if sensors.peripherals.isEmpty {
                        Text("LOOKING FOR DEVICES…")
                            .font(Theme.pixel(10, .heavy)).kerning(1.2)
                            .foregroundStyle(Theme.inkFaint)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .padding(.vertical, 8)
                    } else {
                        ForEach(sensors.listedDevices, id: \.peripheral.identifier) { entry in
                            DeviceRow(name: entry.peripheral.name ?? "Unnamed device", link: entry.link) {
                                if entry.link == .mine {
                                    sensors.disconnect(entry.peripheral)
                                } else {
                                    sensors.connect(entry.peripheral)
                                }
                            }
                        }
                    }
                }
                .padding(8)
            }
            .frame(height: 140)
            .pixelBox(fill: Color.black.opacity(0.45), border: Theme.cyan, bevel: false)
        }
    }

    #if PRO
    private var accountStep: some View {
        VStack(alignment: .leading, spacing: 12) {
            heading("Push workouts to Strava")
            paragraph("Sign in to your TrainPane account with email or Google (free; after 30 days it asks whether you'd like to support it for $1.99 a month), then connect Strava. When a workout ends, TrainPane asks whether to push it or trash it. Optional: you can also save a TCX file from any workout and upload it yourself.")
            VStack(alignment: .leading, spacing: 10) {
                checkRow("TrainPane account", done: account.state == .signedIn,
                         detail: account.state == .signedIn ? (account.email.isEmpty ? "signed in" : account.email) : nil) {
                    if account.state == .signedOut {
                        ChromeButton(title: "Sign in", glyph: "⎆", tint: Theme.lime) { account.signIn() }
                    }
                }
                checkRow("Strava", done: account.stravaConnected,
                         detail: account.stravaConnected ? (account.user?.strava.athleteName ?? "connected") : nil) {
                    if account.state == .signedIn && !account.stravaConnected {
                        StravaConnectKey(account: account)
                    }
                }
            }
            .padding(12)
            .frame(maxWidth: .infinity, alignment: .leading)
            .pixelBox(fill: Color.black.opacity(0.45), border: Theme.lime, bevel: false)
            if !account.status.isEmpty {
                HStack(spacing: 8) {
                    if account.busy { ProgressView().controlSize(.small).tint(Theme.lime) }
                    Text(account.status.uppercased())
                        .font(Theme.pixel(9, .heavy)).kerning(1)
                        .foregroundStyle(Theme.inkMuted)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            Text("COMPATIBLE WITH STRAVA")
                .font(Theme.pixel(8, .heavy)).kerning(1.2)
                .foregroundStyle(Theme.inkFaint)
        }
    }
    #endif

    private var units: some View {
        VStack(alignment: .leading, spacing: 12) {
            heading("Miles or kilometers?")
            paragraph("Used for distance and pace. You can switch any time with the MI/KM switch on the distance panel.")
            HStack(spacing: 10) {
                ChromeButton(title: "Miles", glyph: distanceKm ? "○" : "●", tint: distanceKm ? nil : Theme.lime) { distanceKm = false }
                ChromeButton(title: "Kilometers", glyph: distanceKm ? "●" : "○", tint: distanceKm ? Theme.lime : nil) { distanceKm = true }
            }
            #if PRO
            Toggle(isOn: Binding(get: { shareUsage }, set: { Usage.shared.setEnabled($0) })) {
                Text("Share usage data to help improve TrainPane")
                    .font(Theme.pixel(10, .heavy)).foregroundStyle(Theme.ink)
            }
            .toggleStyle(.checkbox)
            .padding(.top, 8)
            paragraph("Off unless you tick it. Counts like the app version, which panels and features get used and how workouts end, under a random ID that isn't your account. Never workout data. Help → Share Usage Data turns it off again.")
            #endif
            paragraph("That's it. Start a workout from the Workout key on the toolbar, and use the Overlay key to float your panels over whatever's on screen.")
                .padding(.top, 8)
        }
    }

    // MARK: Chrome

    private var progress: some View {
        HStack(spacing: 6) {
            Text("TRAINPANE SETUP").font(Theme.pixel(10, .black)).kerning(2).foregroundStyle(Theme.lime)
            Spacer(minLength: 8)
            ForEach(Step.allCases, id: \.rawValue) { item in
                Text(item.title)
                    .font(Theme.pixel(8, .heavy)).kerning(1)
                    .foregroundStyle(item == step ? Theme.panelDark : (item.rawValue < step.rawValue ? Theme.ink : Theme.inkFaint))
                    .padding(.horizontal, 6).padding(.vertical, 3)
                    .background(item == step ? Theme.lime : Color.clear)
            }
        }
    }

    private var footer: some View {
        HStack(spacing: 10) {
            if step != .welcome {
                ChromeButton(title: "Back", glyph: "◁") { move(-1) }
            }
            Spacer(minLength: 0)
            switch step {
            case .safety:
                ChromeButton(title: "I understand", glyph: "✓", tint: safetyAccepted ? Theme.lime : nil) {
                    guard safetyAccepted else { return }
                    SessionLog.shared.info("app", "Safety notice accepted (v\(Onboarding.version))")
                    move(1)
                }
                .opacity(safetyAccepted ? 1 : 0.5)
            #if PRO
            case .account:
                ChromeButton(title: isStepDone ? "Next" : "Skip for now", glyph: "▷", tint: isStepDone ? Theme.lime : nil) { move(1) }
            #endif
            case .devices:
                ChromeButton(title: isStepDone ? "Next" : "Skip for now", glyph: "▷", tint: isStepDone ? Theme.lime : nil) { move(1) }
            case .units:
                ChromeButton(title: "Start training", glyph: "▶", tint: Theme.lime) {
                    finished = true
                    finish()
                }
            case .welcome:
                ChromeButton(title: "Get started", glyph: "▷", tint: Theme.lime) { move(1) }
            }
        }
    }

    private var isStepDone: Bool {
        switch step {
        case .devices: return !sensors.connectedIDs.isEmpty
        #if PRO
        case .account: return account.stravaConnected
        #endif
        default: return true
        }
    }

    private func move(_ delta: Int) {
        guard let next = Step(rawValue: step.rawValue + delta) else { return }
        // The safety step can't be passed without accepting it.
        if delta > 0, step == .safety, !safetyAccepted { return }
        step = next
    }

    // MARK: Bluetooth

    private var bluetoothSummary: String {
        switch CBManager.authorization {
        case .denied, .restricted: return "TrainPane isn't allowed to use Bluetooth"
        case .notDetermined: return "Waiting for Bluetooth permission"
        default: return sensors.status
        }
    }

    private var bluetoothColor: Color {
        switch CBManager.authorization {
        case .denied, .restricted: return Color(hex: 0xFF4B4B)
        case .notDetermined: return Theme.amber
        default: return sensors.status.lowercased().contains("unavailable") ? Color(hex: 0xFF4B4B) : Theme.lime
        }
    }

    private func openBluetoothSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Bluetooth") {
            NSWorkspace.shared.open(url)
        }
    }

    // MARK: Pieces

    private func heading(_ text: String) -> some View {
        Text(text)
            .font(.system(size: 20, weight: .bold))
            .foregroundStyle(Theme.ink)
            .fixedSize(horizontal: false, vertical: true)
    }

    private func paragraph(_ text: String) -> some View {
        Text(text)
            .font(.system(size: 13))
            .foregroundStyle(Theme.inkMuted)
            .lineSpacing(2)
            .fixedSize(horizontal: false, vertical: true)
    }

    private func bullet(_ text: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text("▸").font(Theme.pixel(10, .black)).foregroundStyle(Theme.amber)
            paragraph(text)
        }
    }

    private func statusLight(_ color: Color) -> some View {
        Rectangle().fill(color).frame(width: 8, height: 8).phosphor(color, radius: 5)
    }

    private func checkRow<Action: View>(_ title: String, done: Bool, detail: String?, @ViewBuilder action: () -> Action) -> some View {
        HStack(spacing: 10) {
            Text(done ? "✓" : "○")
                .font(Theme.pixel(12, .black))
                .foregroundStyle(done ? Theme.lime : Theme.inkFaint)
            VStack(alignment: .leading, spacing: 2) {
                Text(title.uppercased()).font(Theme.pixel(10, .heavy)).kerning(1).foregroundStyle(Theme.ink)
                if let detail {
                    Text(detail).font(.system(size: 12)).foregroundStyle(Theme.inkMuted)
                }
            }
            Spacer(minLength: 0)
            action()
        }
    }
}
