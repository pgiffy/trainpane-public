import SwiftUI
import AppKit
import WebKit

// MARK: - Territory (optional panel)

/// Runs the core's `TerritoryGame` for the panel: reads steering from the keyboard and a
/// paired Zwift Ride, power from the sensors, and steps the game 30 times a second. The
/// rules — movement, trail, capture, the bots — are all in `core/src/territory.rs`. The
/// board is kept on the TrainPane server: loaded when the panel opens, saved after
/// ground changes hands and when it closes.
@MainActor
final class TerritoryController: ObservableObject {
    enum Sync: Equatable {
        case signedOut, loading, saving, saved, offline
    }

    @Published private(set) var frame: TerritoryFrame?
    /// 1 right after a capture, fading to 0, for the highlight.
    @Published private(set) var highlight = 0.0
    /// 1 right after a bot cuts the trail, fading to 0.
    @Published private(set) var cutFlash = 0.0
    @Published private(set) var sync = Sync.signedOut
    /// Rides loops on its own; steering still takes over while held. Remembered.
    @Published var autopilot = UserDefaults.standard.bool(forKey: "territory.autopilot") {
        didSet { UserDefaults.standard.set(autopilot, forKey: "territory.autopilot") }
    }

    /// 2000 × 2000 cells of 2 m: a 4 km square.
    static let boardCells: UInt32 = 2000
    private let game = TerritoryGame(width: boardCells, height: boardCells)
    private var held: Set<UInt16> = []
    private var keyMonitor: Any?
    private var resignObserver: NSObjectProtocol?
    private var captureAt: TimeInterval?
    private var cutAt: TimeInterval?
    private weak var account: AccountStore?
    private var ready = false
    /// Only a board that loaded (or was confirmed absent) is saved, so a failed load never
    /// overwrites the athlete's ground with a fresh board.
    private var canSave = false
    private var savedRevision: UInt64 = 0
    private var savedAt: TimeInterval = 0
    private var saving = false
    /// The Zwift Ride's press count last seen, so each new press toggles autopilot once.
    private var ridePresses: Int?

    /// W is a stand-in pedal for playing without a trainer; S coasts.
    static let pedalWatts = 200.0
    private static let highlightSeconds = 1.5
    /// Changed ground is saved at most this often while riding.
    private static let saveEvery: TimeInterval = 20

    private enum Key {
        static let a: UInt16 = 0, s: UInt16 = 1, d: UInt16 = 2, w: UInt16 = 13
        static let left: UInt16 = 123, right: UInt16 = 124, down: UInt16 = 125, up: UInt16 = 126
        static let all: Set<UInt16> = [a, s, d, w, left, right, down, up]
    }

    /// Takes WASD and the arrow keys while the panel is open, except when something that
    /// types has focus (the whiteboard, a web page, the workout creator), and loads the
    /// saved board.
    func start(account: AccountStore) {
        guard keyMonitor == nil else { return }
        self.account = account
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .keyUp]) { [weak self] event in
            let code = event.keyCode
            let down = event.type == .keyDown
            guard Key.all.contains(code), event.modifierFlags.isDisjoint(with: [.command, .control, .option]) else { return event }
            let taken = MainActor.assumeIsolated { () -> Bool in
                guard let self, NSApp.keyWindow?.typingHasFocus != true else { return false }
                if down { self.held.insert(code) } else { self.held.remove(code) }
                return true
            }
            return taken ? nil : event
        }
        // A key released while another app has focus never reaches us.
        resignObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didResignActiveNotification, object: nil, queue: .main
        ) { [weak self] _ in
            MainActor.assumeIsolated { self?.held.removeAll() }
        }
        load()
    }

    func stop() {
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        if let resignObserver { NotificationCenter.default.removeObserver(resignObserver) }
        keyMonitor = nil
        resignObserver = nil
        held.removeAll()
        // Where the rider stopped, even if no ground changed.
        save(force: true)
    }

    private func load() {
        guard !ready else { return }
        guard let account, account.state == .signedIn else {
            sync = .signedOut
            ready = true
            return
        }
        sync = .loading
        Task {
            do {
                if let board = try await account.loadTerritory() { try game.load(snapshot: board) }
                canSave = true
                sync = .saved
            } catch {
                SessionLog.shared.error("territory", "Couldn't load the board: \(error.localizedDescription)")
                sync = .offline
            }
            ready = true
        }
    }

    private func save(force: Bool = false) {
        guard canSave, !saving, let account, let frame else { return }
        let now = ProcessInfo.processInfo.systemUptime
        guard force || (frame.revision != savedRevision && now - savedAt >= Self.saveEvery) else { return }
        let revision = frame.revision
        let board = game.snapshot()
        saving = true
        sync = .saving
        savedAt = now
        Task {
            defer { saving = false }
            do {
                try await account.saveTerritory(board)
                savedRevision = revision
                sync = .saved
            } catch {
                SessionLog.shared.error("territory", "Couldn't save the board: \(error.localizedDescription)")
                sync = .offline
            }
        }
    }

    func tick(_ s: SensorSnapshot, rideSteer: Int8, ridePresses presses: Int, view: (width: UInt32, height: UInt32)) {
        if let ridePresses, presses != ridePresses { autopilot.toggle() }
        ridePresses = presses
        guard ready else { return }
        let now = ProcessInfo.processInfo.systemUptime
        var watts = s.hasPower ? s.powerWatts : 0
        if held.contains(Key.w) || held.contains(Key.up) { watts = max(watts, Self.pedalWatts) }
        if held.contains(Key.s) || held.contains(Key.down) { watts = 0 }
        let keys = (held.contains(Key.d) || held.contains(Key.right) ? 1 : 0)
            - (held.contains(Key.a) || held.contains(Key.left) ? 1 : 0)
        let steer = Int8(max(-1, min(1, keys + Int(rideSteer))))

        let next = game.step(input: TerritoryInput(now: now, powerWatts: watts, steer: steer, autopilot: autopilot,
                                                   viewWidth: view.width, viewHeight: view.height))
        if let frame {
            if next.captures != frame.captures, next.captures > 0 { captureAt = now }
            if next.trailCuts != frame.trailCuts { cutAt = now }
        }
        frame = next
        highlight = captureAt.map { max(0, 1 - (now - $0) / Self.highlightSeconds) } ?? 0
        cutFlash = cutAt.map { max(0, 1 - (now - $0) / Self.highlightSeconds) } ?? 0
        save()
    }
}

/// A top-down capture game. The rider moves at the speed their power holds and steers with
/// A/D (or ←/→) or a Zwift Ride's left and right controls. Leaving home ground lays a
/// trail; closing it captures everything inside. Bots ride the same board.
struct TerritoryPanel: View {
    @ObservedObject var store: TerritoryStore
    @ObservedObject var sensors: SensorStore
    let account: AccountStore
    let canvas: CGSize
    var customizing = false
    let onClose: () -> Void

    @StateObject private var controller = TerritoryController()

    private static let size = CGSize(width: 360, height: 300)
    /// Board cells across the panel's width; the camera follows the rider.
    private static let viewCells = 48.0
    /// The window of board the core returns: the panel plus a cell of margin each way.
    private static let view = (width: UInt32(viewCells) + 2, height: UInt32((viewCells * size.height / size.width).rounded(.up)) + 2)
    /// Full scale of the speed bar.
    private static let topSpeedKmh = 60.0
    private static let tick = Timer.publish(every: 1.0 / 30.0, on: .main, in: .common).autoconnect()

    /// The bots' colours, by owner id 2….
    private static let botColors: [Color] = [Theme.amber, Theme.violet, Color(hex: 0xFF8A3D), Color(hex: 0xFF4B4B), Color(hex: 0x3BFFB0)]

    static func color(owner: UInt8) -> Color {
        owner == 1 ? Theme.cyan : botColors[(Int(owner) - 2) % botColors.count]
    }

    var body: some View {
        MovablePanel(
            geometry: $store.geometry,
            canvas: canvas,
            customizing: customizing,
            config: PanelConfig(
                title: "Territory", glyph: "◩", tint: Theme.lime,
                baseSize: Self.size,
                closable: true,
                segments: PanelSegments(labels: ["AUTO"], selected: controller.autopilot ? 0 : -1) { _ in controller.autopilot.toggle() }
            ),
            onClose: onClose
        ) {
            ZStack(alignment: .topLeading) {
                Canvas { context, size in
                    if let frame = controller.frame {
                        Self.draw(frame, highlight: controller.highlight, cutFlash: controller.cutFlash, in: &context, size: size)
                    }
                }
                hud
            }
            .frame(width: Self.size.width, height: Self.size.height)
            .clipped()
            // The board is to look at; clicks belong to the panel (move, close).
            .allowsHitTesting(false)
        }
        .onAppear { controller.start(account: account) }
        .onDisappear { controller.stop() }
        .onReceive(Self.tick) { _ in controller.tick(sensors.snapshot, rideSteer: sensors.rideSteer, ridePresses: sensors.rideAutopilotPresses, view: Self.view) }
    }

    /// The leaderboard in the corner and the controls along the bottom; speed and ground
    /// ride with the arrows, drawn on the board.
    private var hud: some View {
        VStack(alignment: .leading, spacing: 2) {
            if let frame = controller.frame {
                ForEach(Array(Self.standings(frame).enumerated()), id: \.offset) { place, standing in
                    HStack(spacing: 5) {
                        Text("\(place + 1)")
                            .frame(width: 10, alignment: .trailing)
                            .foregroundStyle(Theme.inkFaint)
                        Rectangle().fill(standing.color).frame(width: 6, height: 6)
                        Text(standing.name.uppercased())
                            .frame(width: 34, alignment: .leading)
                            .foregroundStyle(standing.isPlayer ? Theme.lime : Theme.inkMuted)
                        Text(Self.count(standing.cells))
                            .frame(width: 44, alignment: .trailing)
                            .foregroundStyle(standing.isPlayer ? Theme.lime : Theme.ink)
                    }
                    .font(Theme.pixel(8, .black)).kerning(0.6)
                }
            }
            Spacer(minLength: 0)
            Text(syncText)
                .font(Theme.pixel(7, .heavy)).kerning(1).foregroundStyle(Theme.inkFaint)
            Text(controller.autopilot ? "AUTOPILOT · A/D OR RIDE TAKES OVER · RIDE Y OFF" : "A/D OR ZWIFT RIDE STEER · W PEDAL · S COAST · RIDE Y AUTO")
                .font(Theme.pixel(7, .heavy)).kerning(1).foregroundStyle(Theme.inkFaint)
        }
        .padding(8)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private struct Standing {
        let name: String
        let cells: UInt32
        let color: Color
        let isPlayer: Bool
    }

    /// Everyone by ground held, most first; the player wins a tie, as the core's rank does.
    private static func standings(_ frame: TerritoryFrame) -> [Standing] {
        let player = Standing(name: "You", cells: frame.ownedCells, color: Theme.ink, isPlayer: true)
        let bots = frame.riders.map { Standing(name: $0.name, cells: $0.ownedCells, color: color(owner: $0.id), isPlayer: false) }
        return ([player] + bots).enumerated()
            .sorted { $0.element.cells != $1.element.cells ? $0.element.cells > $1.element.cells : $0.offset < $1.offset }
            .map(\.element)
    }

    private static let counter: NumberFormatter = {
        let formatter = NumberFormatter()
        formatter.numberStyle = .decimal
        return formatter
    }()

    /// Cells of ground, grouped: 12,480.
    static func count(_ cells: UInt32) -> String {
        counter.string(from: NSNumber(value: cells)) ?? "\(cells)"
    }

    private var syncText: String {
        switch controller.sync {
        case .signedOut: return "SIGN IN TO KEEP YOUR GROUND"
        case .loading: return "LOADING YOUR BOARD…"
        case .saving: return "SAVING…"
        case .saved: return "SAVED TO YOUR ACCOUNT"
        case .offline: return "OFFLINE · NOT SAVING"
        }
    }

    /// The board in runs of equal cells per row, so a frame is a few hundred rectangles
    /// rather than a few thousand.
    private static func draw(_ frame: TerritoryFrame, highlight: Double, cutFlash: Double, in context: inout GraphicsContext, size: CGSize) {
        let cell = size.width / viewCells
        let center = CGPoint(x: size.width / 2, y: size.height / 2)
        let origin = CGPoint(x: center.x - frame.x * cell, y: center.y - frame.y * cell)
        let screen = { (x: Double, y: Double) in CGPoint(x: origin.x + x * cell, y: origin.y + y * cell) }

        context.fill(Path(CGRect(origin: .zero, size: size)), with: .color(Theme.void))
        let board = CGRect(x: origin.x, y: origin.y, width: CGFloat(frame.width) * cell, height: CGFloat(frame.height) * cell)
        context.fill(Path(board), with: .color(Theme.panelDark))

        // A grid every 8 cells (16 m) that slides by as the rider moves, so speed shows
        // even far from anyone's ground.
        let spacing = 8.0
        var grid = Path()
        var gx = (Double(frame.viewX) / spacing).rounded(.up) * spacing
        while gx <= Double(frame.viewX) + Double(frame.viewWidth) {
            let x = screen(gx, 0).x
            grid.move(to: CGPoint(x: x, y: max(0, board.minY)))
            grid.addLine(to: CGPoint(x: x, y: min(size.height, board.maxY)))
            gx += spacing
        }
        var gy = (Double(frame.viewY) / spacing).rounded(.up) * spacing
        while gy <= Double(frame.viewY) + Double(frame.viewHeight) {
            let y = screen(0, gy).y
            grid.move(to: CGPoint(x: max(0, board.minX), y: y))
            grid.addLine(to: CGPoint(x: min(size.width, board.maxX), y: y))
            gy += spacing
        }
        context.stroke(grid, with: .color(Theme.ink.opacity(0.07)), lineWidth: 1)

        let (w, h) = (Int(frame.viewWidth), Int(frame.viewHeight))
        let captured = Theme.lime.opacity(0.35 + 0.6 * highlight)
        frame.cells.withUnsafeBytes { raw in
            let cells = raw.bindMemory(to: UInt8.self)
            for row in 0..<h {
                var col = 0
                while col < w {
                    let value = cells[row * w + col]
                    var end = col + 1
                    while end < w, cells[row * w + end] == value { end += 1 }
                    let owner = value & 0x0F
                    if owner != 0 {
                        let color: Color
                        if value & 0x10 != 0 {
                            color = owner == 1 ? Theme.magenta.opacity(0.85) : Self.color(owner: owner).opacity(0.8)
                        } else if value & 0x20 != 0, highlight > 0 {
                            color = captured
                        } else {
                            color = Self.color(owner: owner).opacity(owner == 1 ? 0.35 : 0.28)
                        }
                        let corner = screen(Double(Int(frame.viewX) + col), Double(Int(frame.viewY) + row))
                        let rect = CGRect(x: corner.x, y: corner.y, width: CGFloat(end - col) * cell, height: cell)
                        context.fill(Path(rect), with: .color(color))
                    }
                    col = end
                }
            }
        }

        for rider in frame.riders {
            let at = screen(rider.x, rider.y)
            guard at.x > -cell * 4, at.x < size.width + cell * 4, at.y > -cell * 4, at.y < size.height + cell * 4 else { continue }
            drawRider(at: at, heading: rider.heading, speedMps: rider.speedMps, cell: cell, scale: 1.1,
                      fill: Self.color(owner: rider.id), stroke: Theme.void, in: &context)
            tag(Text("\(rider.name.uppercased()) \(count(rider.ownedCells))").font(Theme.pixel(7, .black)).foregroundColor(Self.color(owner: rider.id)),
                at: CGPoint(x: at.x, y: at.y + cell * 1.1 + 3), in: &context)
        }
        drawRider(at: center, heading: frame.heading, speedMps: frame.speedMps, cell: cell, scale: 1.4,
                  fill: Theme.ink, stroke: Theme.magenta, in: &context)
        drawPlayerTag(frame, at: center, below: cell * 1.4 + 4, highlight: highlight, cutFlash: cutFlash, in: &context)
    }

    /// Text on a dark plate, so it reads over any ground.
    private static func tag(_ text: Text, at point: CGPoint, in context: inout GraphicsContext) {
        let resolved = context.resolve(text)
        let size = resolved.measure(in: CGSize(width: 400, height: 40))
        let plate = CGRect(x: point.x - size.width / 2 - 3, y: point.y - 1, width: size.width + 6, height: size.height + 2)
        context.fill(Path(plate), with: .color(Theme.void.opacity(0.7)))
        context.draw(resolved, at: CGPoint(x: point.x, y: point.y), anchor: .top)
    }

    /// The player's ground, speed and power under their arrow, with a speed bar, and the
    /// capture and trail-cut flashes above it.
    private static func drawPlayerTag(_ frame: TerritoryFrame, at center: CGPoint, below: CGFloat, highlight: Double, cutFlash: Double,
                                      in context: inout GraphicsContext) {
        let kmh = frame.speedMps * 3.6
        var y = center.y + below
        tag(Text(count(frame.ownedCells)).font(Theme.pixel(12, .black)).foregroundColor(Theme.lime), at: CGPoint(x: center.x, y: y), in: &context)
        y += 16
        tag(Text(String(format: "%.0f KM/H · %.0f W", kmh, frame.powerWatts)).font(Theme.pixel(8, .black)).foregroundColor(Theme.ink),
            at: CGPoint(x: center.x, y: y), in: &context)
        y += 13
        let bar = CGRect(x: center.x - 30, y: y, width: 60, height: 3)
        context.fill(Path(bar), with: .color(Theme.ink.opacity(0.15)))
        let filled = CGRect(x: bar.minX, y: bar.minY, width: bar.width * min(1, kmh / topSpeedKmh), height: bar.height)
        context.fill(Path(filled), with: .linearGradient(Gradient(colors: [Theme.cyan, Theme.lime, Theme.amber]),
                                                          startPoint: CGPoint(x: bar.minX, y: 0), endPoint: CGPoint(x: bar.maxX, y: 0)))
        var above = center.y - below - 12
        if highlight > 0 {
            tag(Text("+\(frame.lastCaptureCells) CAPTURED").font(Theme.pixel(8, .black)).foregroundColor(Theme.amber.opacity(highlight)),
                at: CGPoint(x: center.x, y: above), in: &context)
            above -= 13
        }
        if cutFlash > 0 {
            tag(Text("TRAIL CUT").font(Theme.pixel(8, .black)).foregroundColor(Theme.magenta.opacity(cutFlash)),
                at: CGPoint(x: center.x, y: above), in: &context)
        }
    }

    /// An arrow along the heading, with speed lines behind it as long as the speed is high.
    private static func drawRider(at point: CGPoint, heading: Double, speedMps: Double, cell: CGFloat, scale: CGFloat,
                                  fill: Color, stroke: Color, in context: inout GraphicsContext) {
        let r = cell * scale
        let place = CGAffineTransform(rotationAngle: heading).concatenating(CGAffineTransform(translationX: point.x, y: point.y))
        // About 3.5 cells of streak at 34 km/h.
        let streak = CGFloat(speedMps) * cell * 0.38
        if streak > 0.5 {
            var lines = Path()
            for offset in [-0.45, 0.0, 0.45] {
                let length = streak * (offset == 0 ? 1 : 0.7)
                lines.move(to: CGPoint(x: -r * 0.6, y: r * offset))
                lines.addLine(to: CGPoint(x: -r * 0.6 - length, y: r * offset))
            }
            context.stroke(lines.applying(place), with: .color(fill.opacity(0.45)), style: StrokeStyle(lineWidth: 1.2, lineCap: .round))
        }
        var arrow = Path()
        arrow.move(to: CGPoint(x: r, y: 0))
        arrow.addLine(to: CGPoint(x: -r * 0.7, y: r * 0.65))
        arrow.addLine(to: CGPoint(x: -r * 0.35, y: 0))
        arrow.addLine(to: CGPoint(x: -r * 0.7, y: -r * 0.65))
        arrow.closeSubpath()
        let placed = arrow.applying(place)
        context.fill(placed, with: .color(fill))
        context.stroke(placed, with: .color(stroke), lineWidth: 1.5)
    }
}
